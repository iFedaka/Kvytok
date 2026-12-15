#!/usr/bin/env bash
# A message whose step is committed but never acknowledged is delivered again, and must change
# nothing the second time. The worker's fault injection (FaultInjection__SkipAckUpToDelivery) makes
# that happen to every message on purpose: it handles the message, commits, then drops the ack,
# SKIP times in all. This turns it on, drives payments through the Api with k6, turns it off, and
# counts in the worker's log:
#
#   confirmed by payment      must equal SEATS: each reservation confirmed once, never twice
#   delivered again; skipped  must be at least the redeliveries this run forced
#
# The deployed worker has minReplicas 0 and the 30-second hold would expire reservations while it
# starts, so the worker is held at one replica for the run and put back after.
#
#   tests/load/lost-ack.sh                 # 100 seats, 3 dropped acks per message
#   SEATS=50 SKIP=5 tests/load/lost-ack.sh
#
# Needs k6 and a logged-in az. Console logs reach Log Analytics a few minutes late (docs/deploy.md).
set -uo pipefail

here="$(cd "$(dirname "$0")" && pwd)"
results="${RESULTS_DIR:-$here/results}"
rg="${RESOURCE_GROUP:-rg-kvytok-dev}"
seats="${SEATS:-100}"
skip="${SKIP:-3}"
log_wait="${LOG_WAIT_S:-900}"
run_id="$(date -u +%m%d%H%M%S)"
started="$(date -u +%Y-%m-%dT%H:%M:%SZ)"
mkdir -p "$results"
out="$results/lost-ack-$run_id.txt"

restore() {
    echo "restoring the worker: fault injection off, minReplicas 0"
    az containerapp update -n worker -g "$rg" --min-replicas 0 \
        --remove-env-vars FaultInjection__SkipAckUpToDelivery -o none
}

command -v az >/dev/null || { echo "az is required"; exit 2; }
command -v k6 >/dev/null || { echo "k6 is required"; exit 2; }

trap restore EXIT
echo "fault injection on: ack dropped through delivery $skip; worker held at one replica"
rev="$(az containerapp update -n worker -g "$rg" --min-replicas 1 \
    --set-env-vars "FaultInjection__SkipAckUpToDelivery=$skip" \
    --query properties.latestRevisionName -o tsv | tr -d '\r')"
[ -n "$rev" ] || { echo "could not tell which revision the update created"; exit 2; }

# Before the first payment the new revision must be running and no other may be: a replica of the
# revision before it (left by an earlier run's restore, say) has no fault injection, and would
# take payments off the queue and apply them without a redelivery.
echo "waiting for revision $rev to be the only one running"
ready=0
for _ in $(seq 1 60); do
    mine="$(az containerapp replica list -n worker -g "$rg" --revision "$rev" --query 'length(@)' -o tsv 2>/dev/null | tr -d '\r')"
    others="$(az containerapp revision list -n worker -g "$rg" --query "length([?properties.active && name!='$rev'])" -o tsv 2>/dev/null | tr -d '\r')"
    if [ "${mine:-0}" -ge 1 ] && [ "${others:-1}" -eq 0 ]; then ready=1; break; fi
    sleep 5
done
[ "$ready" -eq 1 ] || { echo "revision $rev was not the only one running after 5 minutes"; exit 2; }

k6 run -q -e RUN_ID="$run_id" -e SEATS="$seats" "$here/lost-ack.js"
k6_status=$?

# 1 + 1/2 payment messages per seat: every odd-numbered seat is paid twice under one reference.
# Each copy is delivered skip + 1 times; one delivery of one copy per seat is the real step.
copies=$(( seats + (seats + 1) / 2 ))
min_skipped=$(( copies * (skip + 1) - seats ))

ws="$(az monitor log-analytics workspace list -g "$rg" --query "[0].customerId" -o tsv | tr -d '\r')"
body="$(mktemp)"
cat > "$body" <<EOF
{"query":"ContainerAppConsoleLogs_CL | where TimeGenerated > datetime($started) | where ContainerAppName_s == 'worker' and Log_s has 'la-$run_id-' | summarize confirmed = countif(Log_s has 'confirmed by payment'), skipped = countif(Log_s has 'was delivered again; skipped'), revisions = dcountif(RevisionName_s, Log_s has 'confirmed by payment')"}
EOF

confirmed=0 skipped=0 revisions=0
deadline=$(( $(date +%s) + log_wait ))
while :; do
    # tsv puts each value of the row on a line of its own, and az on Windows ends them with CR
    { read -r confirmed; read -r skipped; read -r revisions; } < <(az rest --method post --url "https://api.loganalytics.io/v1/workspaces/$ws/query" \
        --resource https://api.loganalytics.io --body "@$body" --query "tables[0].rows[0]" -o tsv 2>/dev/null | tr -d '\r')
    confirmed=${confirmed:-0}; skipped=${skipped:-0}; revisions=${revisions:-0}
    # the logs arrive late: wait until the run's confirmations are all in, then judge
    [ "$confirmed" -ge "$seats" ] && [ "$skipped" -ge "$min_skipped" ] && break
    [ "$(date +%s)" -ge "$deadline" ] && break
    echo "log analytics so far: confirmed $confirmed of $seats, skipped $skipped of at least $min_skipped"
    sleep 30
done
rm -f "$body"

verdict=PASS
[ "$k6_status" -eq 0 ] || verdict=FAIL
[ "$confirmed" -eq "$seats" ] || verdict=FAIL
[ "$skipped" -ge "$min_skipped" ] || verdict=FAIL
# every confirmation must come from the one revision that had fault injection on
[ "$revisions" -eq 1 ] || verdict=FAIL

{
    echo "Lost-ack run $run_id, $started, $seats seats, ack dropped through delivery $skip"
    echo "k6 exit status:                       $k6_status"
    echo "confirmed by payment (want $seats):        $confirmed"
    echo "delivered again; skipped (want >= $min_skipped): $skipped"
    echo "revisions that confirmed (want 1):    $revisions"
    echo "$verdict"
} | tee "$out"

[ "$verdict" = PASS ]
