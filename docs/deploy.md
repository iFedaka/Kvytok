# Deploying Kvytok

A runbook, not a tutorial. It assumes the deploy works, and tells you what to do
when it doesn't, what can no longer be changed, and how to tell whether a deploy
actually succeeded rather than merely finished.

## What gets deployed

Two Container Apps (`api`, `worker`), one Container Apps job (`migrator`), one
Azure SQL database, a Container Registry, a Container Apps environment, a Log
Analytics workspace and an Application Insights component that stores its data in
that same workspace, all into the resource group `rg-kvytok-dev` in
**Sweden Central**.

```powershell
azd provision     # shared infrastructure: resource group, registry, environment, SQL
azd deploy        # the Container Apps themselves, built from the Aspire manifest
```

`azd up` runs both, but run them separately — see "Known failures". Note the
split: the Container Apps are created by **deploy**, not by provision. Changing
ingress or replica counts in the AppHost takes effect on a deploy, and
`azd provision` will correctly report "no changes".

The infrastructure is committed. `infra/` holds the Bicep for provision, and
`src/Kvytok.AppHost/infra/` holds the per-app templates that deploy fills in.
azd generated both from the AppHost (`azd infra gen`) and now reads the files
instead of the AppHost. A change to the AppHost's Azure shape (scale, ingress,
probes, a new resource) does nothing until you regenerate and commit the files.

When a regeneration adds an output to `main.bicep` that an app template reads
(for example `MESSAGING_NAME`, which the worker's scale rule needs), run
`azd provision` before `azd deploy`, or the template is filled with an empty value.

Deploying from a clean machine also needs the environment to exist first:

```powershell
azd env new kvytok-dev     # prompts for subscription and location
```

**The public URL is not stable across teardowns.** The environment's default
domain is minted when the Container Apps environment is created, so every
`azd down` followed by `azd up` produces a different hostname. Anywhere the API
address is published (e.g. README) has to be updated after a rebuild.
If that becomes a problem, the fix is a custom domain, not a convention.

## Decisions that cannot be undone

**The region is Sweden Central, permanently.** The Azure SQL free offer binds to
one region per subscription and does not move. Relocating compute would leave the
free database behind and start a real bill.

**Not every region is available.** This subscription is refused SQL provisioning
in North Europe (`ProvisioningDisabled`), and was earlier refused App Service in
West Europe (`RequestDisallowedByAzure`). These are subscription-level
restrictions and are not visible in advance. To test a region before committing
to it, create a throwaway logical server — it costs nothing and fails in about
eight seconds if the region is closed:

```powershell
az sql server create -g rg-kvytok-dev -n kvytok-probe-REGION -l REGION `
  -u probeadmin -p "Probe-$((New-Guid).Guid)"
az sql server delete -g rg-kvytok-dev -n kvytok-probe-REGION --yes
```

**The region lives in the azd environment, not in the command.** Re-running
`azd up` does not ask again; it silently reuses the stored region. To change it,
delete `.azure/<env>/` and recreate the environment under the same name.

## The probe port

Health endpoints are not served on the public ingress. They are bound to port
**8081**, which is not routed externally, and gated by a key in a request header.
The branch is terminal: that port serves exactly two paths and nothing else.

Three behaviours, all worth re-checking after any change to the pipeline:

| Request on 8081 | Expected |
| --- | --- |
| `/alive` without the key | `401` with a `WWW-Authenticate` header |
| `/alive` with the key | `200 Healthy` |
| `/` with the key | `404` — the port is not the application |

On the public address, `/health` and `/alive` return 404. That is the control
working, not a fault.

The platform uses the same port. The API has a liveness probe on `/alive` and a
readiness probe on `/health`, both sending the key (`HealthProbes.cs` in the
AppHost). Probe headers cannot reference secrets, so the key also appears in
plain text in the app's probe configuration. The worker has no ingress and no
probes.

The key is a Container App secret. To read it:

```powershell
az containerapp secret list -g rg-kvytok-dev -n api -o table
```

Never paste its value into a commit, an issue, or a chat.

## The payment webhook is open

`POST /reservations/{id}/payments` takes no key, on purpose, so that a reviewer
can run the demo from Scalar alone. A caller can only report a payment; the
worker decides whether it confirms anything. If that ever needs closing, the
probe port's header-key check is the pattern to copy.

## Database roles

Aspire makes every identity `db_owner`: each `*-roles-sql` module in `infra/` ends with
`ALTER ROLE db_owner ADD MEMBER`, for the API and worker as well as the migrator. In
`Aspire.Hosting.Azure.Sql` 13.6.3 the role is a literal inside the generated deployment
script, `WithRoleAssignments` takes Azure RBAC roles rather than database roles, and
editing the modules by hand is erased by the next `azd infra gen`.

So the migrator takes it back. It already runs after every deploy, signs in by managed
identity, and is `db_owner`, which is the permission needed to change role membership.
After applying migrations it moves the API's and worker's users to `db_datareader` and
`db_datawriter` and drops them from `db_owner`. That is all they need: their raw SQL is
`SET LOCK_TIMEOUT`, lock hints and an `UPDATE ... OUTPUT`. The three changes run in one
transaction, so a failure leaves the user in `db_owner` for the next run to retry, never
in all three roles. The narrower roles are added before `db_owner` is dropped, and every
step checks membership first, so a re-run changes nothing. The AppHost passes the two user
names (`DatabaseRoles.cs`) as `Database__ReadWriteUsers__0` and `__1` on the job, taken
from the identities' Bicep outputs; a name with no user behind it fails the job, and so
the deploy.

The cost is a window: from the moment Aspire's role script grants `db_owner` until the
migrator finishes in the postdeploy hook, the API and worker are owners. In Azure nothing
orders the migrator before the apps (`WaitForCompletion` does that locally only); the
postdeploy hook is what runs it. The window is accepted deliberately, and the deploy fails
closed if the end state is wrong: after narrowing, the migrator reads
`sys.database_role_members` back and throws if either user is still in `db_owner`, which
fails the job, the hook and `azd deploy`. The database is the witness, not the migrator's
own statements. The AppHost also sets `Database__NarrowingRequired` on the job in Azure, and the migrator
refuses to run if it is set and no users arrived, because an empty list narrows nobody and
finds nobody to complain about. Locally it is unset and an empty list is fine. The predicate is tested against SQL Server in a container
(`ReadWriteRolesTests`), with plain users standing in for the Entra ones; the Entra part is
only proved by a real deploy.

Two cases stay open, on purpose:

- **The migrator fails.** The deploy fails, but the API and worker keep running as
  `db_owner` until the hook is rerun (`./scripts/run-migrations.ps1`).
- **The hook is bypassed**, for example `azd provision` or a portal redeploy, which re-runs
  Aspire's `db_owner` grant with no hook after it. Rerun the hook.

The apps do not check their own membership at startup and refuse to boot. That would turn a
permission drift they cannot fix into an outage, for a condition caused by bypassing the
deployment path. A consumer that fails closed on a grant it does not own trades a
recoverable misconfiguration for an unrecoverable one.

## Verifying a deploy

A green `azd deploy` does not mean a correct deploy. Check each of these.

**Shape of the apps.**

```powershell
az containerapp list -g rg-kvytok-dev `
  --query "[].{name:name, external:properties.configuration.ingress.external, min:properties.template.scale.minReplicas, max:properties.template.scale.maxReplicas}" -o table
```

Expected: `api` external `True` with 0–3 replicas, `worker` with no ingress at
all and 0–1, plus a scale rule on the queue (below). Container Apps default to min 1 / max 10 and no external ingress, so
both must be set explicitly in the AppHost. Getting this wrong gives you either a
round-the-clock bill or an API nobody outside can reach.

**Probes are configured.**

```powershell
az containerapp show -g rg-kvytok-dev -n api --query "properties.template.containers[0].probes[].{type:type, path:httpGet.path, port:httpGet.port}" -o table
```

Expected: `Liveness` on `/alive` and `Readiness` on `/health`, both on 8081.

**The worker can wake itself.**

```powershell
az containerapp show -g rg-kvytok-dev -n worker --query "properties.template.scale" -o json
```

Expected: one `azure-servicebus` rule on `reservations` with `identity` set to the
worker's user-assigned identity, and `pollingInterval: 10`. Without the rule the
worker sits at zero replicas forever and no reservation is ever confirmed or expired.

**Database roles.** The migrator fails the deploy if the API or worker is still `db_owner`,
so a green `azd deploy` already means they are not. Only Aspire's SQL admin identity can sign
in to the database, so to see the full membership the migrator logs it:

```powershell
$ws = az monitor log-analytics workspace list -g rg-kvytok-dev --query "[0].customerId" -o tsv
'{"query":"ContainerAppConsoleLogs_CL | where ContainerJobName_s == ''migrator'' and Log_s has ''Database role members'' | top 1 by TimeGenerated | project Log_s"}' |
  Set-Content "$env:TEMP\roles.json"
az rest --method post --url "https://api.loganalytics.io/v1/workspaces/$ws/query" `
  --resource https://api.loganalytics.io --body "@$env:TEMP\roles.json" --query "tables[0].rows[0][0]" -o tsv
```

(`az rest` because `az monitor log-analytics query` needs an extension. Console logs reach
the workspace a few minutes after the job ends.)

Expected: `api_identity-…` and `worker_identity-…` each in `db_datareader` and
`db_datawriter` only, and `migrator_identity-…` in `db_owner`.

**Hold duration.** The api's `Reservation__HoldFor` is `00:00:30`: the deployed
environment is the demo. The code's own default is ten minutes. `Outbox__Lease` is
`00:00:05` to match (default 30 seconds); the api refuses to start unless the lease,
plus the relay's 10-second drain interval, plus one send (capped at the lease, less a
second kept for recording it) is shorter than the hold.

**The public surface.** The root document returns JSON, `/scalar` renders the API
reference, `/openapi/v1.json` returns the document.

**The probe port**, through the three cases in the table above. There is no
`curl` or `wget` in the runtime image — that is deliberate, a minimal image has
less to patch. Use bash's built-in TCP instead; `/bin/sh` is dash and does not
have it:

```powershell
az containerapp exec -g rg-kvytok-dev -n api --command "/bin/bash"
```

```sh
exec 3<>/dev/tcp/localhost/8081 && \
  printf 'GET /alive HTTP/1.1\r\nHost: localhost\r\nX-Health-Probe-Key: KEY\r\nConnection: close\r\n\r\n' >&3 && \
  cat <&3
```

**Confirmation and expiry, end to end.** In Scalar: create an event, reserve two
seats, pay for one. Within about a minute the paid reservation reads `Confirmed`
and the other `Expired`, its seat `Free` in the event's seat map.

**Logs.** Both apps should be writing to Log Analytics.

**Telemetry.** The api, worker and migrator export traces, metrics and logs to
Application Insights. ServiceDefaults turns the exporter on only when
`APPLICATIONINSIGHTS_CONNECTION_STRING` is set, so an app missing the variable
sends nothing and logs no error. The component has local auth disabled: the
connection string's key is refused, and each app signs in as its own identity,
which holds Monitoring Metrics Publisher on the component and nothing more. A
missing role fails the same quiet way, because the exporter reports its errors
through its own event source rather than the app's log. After a request to the
API, the component's Live Metrics shows it right away. Transaction search and
Logs take a few minutes:

```powershell
az resource list -g rg-kvytok-dev --resource-type Microsoft.Insights/components `
  --query "[].id" -o tsv |
  ForEach-Object { az resource show --ids $_ --query "{name:name, localAuthDisabled:properties.DisableLocalAuth, workspace:properties.WorkspaceResourceId}" -o table }
```

Expected: one component, `localAuthDisabled` `True`, with `workspace` pointing to
the environment's `aspireenvlaw-…` workspace. A second workspace means the sharing in the AppHost
was lost, and teardown then has twice as many workspaces to purge.

**A `GET /events` with no database call is normal, slow or not.** The event list comes from an
in-process HybridCache. When it misses, the query that refills it runs on behalf of every request
waiting for the same entry, outside any one request's trace. So the request that missed shows
no SQL at all, and the query is a trace of its own, about once per replica every 30 seconds. To
see those queries next to the slow request:

```kusto
AppDependencies
| where TimeGenerated > ago(1h) and DependencyType == "SQL"
    and Data has "FROM [Events]" and Data !has "WHERE [e].[Id]"   // the list, not GET /events/{id}
| join kind=leftanti (AppRequests | where TimeGenerated > ago(1h)) on OperationId
| project TimeGenerated, AppRoleInstance, DurationMs
```

## Exercising the relay

The relay only sends what the request's own publish could not, so in normal running it has
nothing to do. To make it work on purpose, for a check or a screenshot of a relayed trace,
turn on the API's failure injection:

```powershell
az containerapp update -g rg-kvytok-dev -n api --set-env-vars Outbox__FailImmediatePublish=true
```

Every reservation's publish then fails as an unreachable broker would: the API logs
"were not published and remain owed", still answers `201`, and leaves both rows in the
outbox. The relay claims them once they are older than the lease and sends them on its next
drain, 5 to 15 seconds after the request, then logs "Relayed 2 owed outbox messages".
In Application Insights the reservation's trace has no `ServiceBusSender.Send` of its own;
an `OutboxRelay.Send` span follows a few seconds later, with the Worker's
`Handle ReservationCreated` under it and `Handle ReservationExpiryDue` at the end of the hold.

Nothing else is affected: payments do not use the outbox, and the queue stays open. Turn it
off when done:

```powershell
az containerapp update -g rg-kvytok-dev -n api --remove-env-vars Outbox__FailImmediatePublish
```

Each update creates a new revision, so the first request after either one meets a cold API.
The setting is not in the deployed template, so the next `azd deploy` removes it too.

## When the app looks dead

Both apps scale to zero. The first request after an idle period wakes a container
and can take several seconds or time out outright. Retry before investigating.

The worker wakes on queue length, polled every 10 seconds, and stays up for the
5-minute cooldown after the queue empties. Reserving a seat publishes
"reservation created" immediately, which wakes it, so in a demo it is usually
already running when the payment and the expiry arrive. From cold, add the polling
interval plus a container start to any confirmation or expiry. Scheduled expiries
do not count as queue length until they fall due, so a pending hold does not keep
the worker awake for its whole duration.

The same applies to logs: at zero replicas there is nothing producing them, so
wake the app with a request before reading.

```powershell
az containerapp logs show -g rg-kvytok-dev -n api --tail 200
```

A useful detail on startup: ASP.NET Core logs `Now listening on:` once per bound
address. If port 8081 is missing from that list, the probe port did not bind and
no amount of header debugging will help.

## Known failures and what they actually mean

**`Failed: Azure SQL Server` in under ten seconds.** Not capacity and not a
timeout — a validation or policy refusal. azd's summary line ("a resource with
this name already exists or is in a conflicting state") is usually noise; the
real message is in the deployment:

```powershell
az deployment group list -g rg-kvytok-dev --query "[?properties.provisioningState=='Failed'].name" -o tsv
az deployment operation group list -g rg-kvytok-dev -n NAME `
  --query "[?properties.provisioningState=='Failed'].properties.statusMessage" -o json
```

**`empty dotnet configuration output`.** The suggestion to set
`EnableSdkContainerSupport` is misleading — the worker builds a valid container
image locally without it. This appeared once during `azd up`, where packaging
overlaps with provisioning, and did not reappear once provision and deploy ran as
separate steps. Treat it as transient; this is why the two commands are split at
the top of this document.

**`CONTAINER1013` on a push, with `Access to the path is denied.`** The registry
is named, but this is not the registry refusing anything — an ACR refusal is
`CONTAINER1005` with a status code. It is a local file-access error from the
SDK's container tooling, which writes the layer tarballs to a temporary file
under `%TEMP%` before uploading them. azd has already logged in by this point,
and the image itself was built: the failing run printed its manifest. Seen once
during `azd deploy`; re-running `azd deploy api` succeeded, and the skipped
`worker` and `migrator` did not need it because their images were already
current. Retry the one service rather than the set. If it repeats, clear stale
`%TEMP%\azd-*` directories and rule out antivirus holding the freshly written
layers; there is nothing to change in Azure.

**`DotNetComponentOperationError: aspire-dashboard`.** The managed Aspire
dashboard failing to provision. It is not deployed here, and the dashboard URL
azd prints is a reserved address that serves nothing. Harmless.

**A resource group that will not recreate.** Soft-deleted resources hold their
names. See "Teardown" — `--purge` does less than its name suggests.

**A 404 where you expected an endpoint.** Two causes seen so far, both worth
checking before suspecting Azure. Endpoints mapped inside
`if (app.Environment.IsDevelopment())` do not exist in a container, where the
environment is Production. And a `UseWhen` branch whose predicate includes an
authorization check falls through to the main pipeline when the check fails,
producing a 404 instead of a 401 — put the branch on the port and the check
inside it.

## Cost

The budget `Budget20` is scoped to the subscription, $20 a month, alerting at
50 / 80 / 100 % by email. **A budget does not stop anything.** It is a
notification, not a cap.

### What the October invoice shows

Two product lines, Compute and Containers (read here as Container Apps and the Container
Registry; the invoice gives only the category). Charges were $8.43: 1 to 23 October Compute
$3.20 and Containers $1.10, then 24 to 31 October Compute $2.85 and Containers $1.28. A $4.30
credit reversed the 1 to 23 October lines, so $4.13 was billed, all of it from 24 to 31
October. The invoice does not say why they were credited. SQL (free offer) and Log Analytics
billed $0.00.

- **The registry is a flat $0.1666 a day**, which is $4.998 over 30 days: Basic at $5 a month,
  prorated (meter "Basic Registry Unit"). Two October periods agree on the rate: 24 to 31 October
  is $1.28 for 8 days, and 1 to 23 October is $1.10, about 7 days, which fits the first deploy
  on 17 October, when the registry was created.
- **Compute is a function of uptime, not load.** The platform's `Replicas` metric, summed per
  day into replica-hours: the Worker ran 16.0 hours on 24 October, 24.0 on 25 October and 9.1 on
  26 October (about 49 replica-hours), then about nothing afterwards. The Api never exceeded 1.2
  hours in a day. The 24 to 31 October invoice line of $2.85 is that stretch: it matches the
  earlier Cost Analysis reading of up to about $1.30 a day to 26 October and under 5 cents a day
  from 27 October (the invoice gives only the eight-day total, so it cannot show the daily split
  itself). The 28 to 29 October load tests were minutes of load and are not what the money paid for.
- **A Container App with no HTTP ingress and no scale rule did not scale to zero**, whatever
  `minReplicas` says. The Worker's Bicep already had `minReplicas: 0, maxReplicas: 1` throughout the
  expensive days; what commit `df84407` added (25 October, 09:12 +0200, 07:12 UTC) was `pollingInterval: 10`
  and the `azure-servicebus` rule on `messageCount: 1`. With no trigger for the platform to
  evaluate, the replica stayed up (the Api scales down because ingress gives it a default HTTP
  rule). The rule did nothing until it was deployed: the Container Apps are created by
  `azd deploy`, not by `azd provision` (see the note near the top of this runbook), and the first
  revision after the commit, `worker--0000002`, was created on 26 October at 08:55 UTC, about 26
  hours after the commit. That is when the replica-hours stop, and two independent sources agree:
  midnight to 08:55 is 8.9 hours, against the metric's 9.1 for that day (the residue is the old
  revision draining). So the $2.85 is what the gap between writing a scale rule and
  deploying it cost, and the Worker has been at about zero since.
- **What bills is uptime beyond the monthly grant.** Compute is free up to a monthly grant and
  billed per second after it. October's was already spent by the build-out (1 to 23 October carried
  $3.20 of compute, credited back, which a free grant would not have produced), so the 49
  replica-hours billed. November's grant is fresh, so even the 10 November run, about 1,430
  reservation requests (271 `201`, 1,159 `409`) and 252 worker messages over about 15 minutes,
  with the Api up 1.2 replica-hours and the Worker 0.4, produced no Container Apps charge (no
  meter at all, 1 to 13 November). That evidence is request telemetry (the `AppRequests` table in
  the Log Analytics workspace, not the `requests` view, which is empty). The run was not
  `hot-seat.js`, which books one seat per event and can only produce one `201` per burst, and no
  summaries of it were kept in the repository.
- **Why the database was awake on days nobody was working.** The vCore meter shows the database
  awake on 1, 2, 3, 4, 7, 9, 10 and 11 November. On 2, 3, 4, 10 and 11 that was the work above.
  On 7 November someone opened the Api reference (`/`, `/scalar`, `/openapi/v1.json`) for two
  seconds, and nothing else: no `POST`. On 1 November at 12:28 UTC and 9 November at 00:47 UTC the
  Api started with no logged request at all. On 1 November it failed three connection attempts
  while the serverless database resumed, then ran its outbox relay for about four minutes. The
  relay is the Api's timer, and a query every few seconds keeps the database from pausing, so any
  wake of the Api costs a few minutes of free database time. What starts the Api with no request
  is not known. The client country on every row is Sweden, so it does not identify callers.
- **Container Instances**, $0.0015 on 4 November only (vCPU and memory duration meters). Which
  resource ran is not identified; Cost Analysis grouped by resource for that day would name it.

### Service Bus namespaces: not billed

Aspire's `AddAzureServiceBus` provisions a Standard namespace, and nothing here needs more
than Basic. `infra/messaging/messaging.module.bicep` defaults to `Standard` with no override.
Standard has an hourly base charge, yet neither the October invoice nor November's Cost
Analysis shows one. Grouped by meter, the only Service Bus meter present is Standard Messaging
Operations, at $0.00 on each of 1 to 13 November. There is no base-unit meter at all, not even
at zero, so the base charge is not being emitted for these namespaces. The subscription is
pay-as-you-go (`PayAsYouGo_2014-09-01`, spending limit off), so a trial or student offer does not
explain it, and neither does the $4.30 October credit, which reversed only the 1 to 23 October
Compute and Containers lines. The cause is unknown.

On 14 November `az servicebus namespace list` showed three Standard namespaces, which were all
alive for 1 to 13 November:

| Resource group | Created (UTC) | What it was |
| --- | --- | --- |
| `rg-aspire-kvytokapphost-bfb3e14c` | 23 Oct 11:31 | Aspire provisioning for a local run; deleted 14 November |
| `rg-kvytok-dev` | 24 Oct 09:25 | the deployed environment (commit 6ec7361) |
| `rg-aspire-kvytokapphost-2e1f7977` | 30 Oct 18:48 | Aspire provisioning for a local run; the one the AppHost's user secrets name (`Azure:ResourceGroup`) |

Aspire's resource groups persist after a local run until deleted, and each holds its own
Service Bus namespace, Application Insights and Log Analytics workspace, so deleting a group
also deletes any local-run traces in it. The two Aspire groups come from two provisioning
identities, at most one still in use. To list what is left:

```
az servicebus namespace list --query "[].{name:name,rg:resourceGroup,sku:sku.name,created:createdAt}" -o table
```

This is Cost Analysis, not an invoice, and the data is still moving: the registry's line for 13 November read $0.1180 in one export (17 hours of the daily rate) and $0.1458 in one taken
later (21 hours). The November invoice (around 1 December 2026) is the final
check, and if a base charge does appear, move to Basic.

The database is on the free offer (`useFreeLimit: true`, `GP_S_Gen5`) with
`freeLimitExhaustionBehavior: AutoPause` — when the monthly allowance is spent
the database pauses rather than billing. Anything that touches the database on
every request spends that allowance, which is the real reason the health endpoint
is not public: `/health` runs a database check, `/alive` does not.

The readiness probe does call `/health`, so a running API replica queries the
database on every probe interval. That cost is accepted: probes run only while a
replica is up, and with scale-to-zero that is a small share of the month. A
readiness check that confirms the database is reachable is worth more than the
allowance it spends. If the allowance starts running out early, drop the database
check from the readiness probe before anything else.

## Teardown

```powershell
azd down --purge --force
```

Expect 18–28 minutes; most of it is the Log Analytics workspace. Measured: 25m30s
without `--purge`, 18m15s with it. Do not interrupt it — a half-deleted resource
group is the worst state to be in.

**`--purge` does not purge Log Analytics, despite reporting that it does.** One
run printed "Done: Purging Log Analytics Workspace" and the workspace was still
soft-deleted afterwards. Verify rather than trust:

```powershell
az monitor log-analytics workspace list-deleted-workspaces -o table
```

Soft-deleted workspaces hold their names for 30 days. This does not block a
redeploy — creating a workspace with the same name, resource group and region
*recovers* the old one — but that means a later deployment silently adopts a
previous environment's logs. To remove one for good you have to recover it first,
and recovery needs the resource group, so the group has to come back briefly:

```powershell
az group create -n rg-kvytok-dev -l swedencentral
$dead = az monitor log-analytics workspace list-deleted-workspaces `
  --query "[?resourceGroup=='rg-kvytok-dev'].name" -o tsv

foreach ($w in $dead) {
  az monitor log-analytics workspace recover -g rg-kvytok-dev -n $w
  az monitor log-analytics workspace delete -g rg-kvytok-dev -n $w --force true --yes
}
az monitor log-analytics workspace list-deleted-workspaces -o table   # expect empty
az group delete -n rg-kvytok-dev --yes
az group exists -n rg-kvytok-dev                                      # must be false
```

The group's own location need not match the workspaces; each restores to its
original region. Wait for `az group exists` to return `false` before the next
`azd up`, which wants the same group name.

When abandoning an environment entirely rather than tidying it,
`az group delete --no-wait` is far faster than `azd down`.

## Deliberately not done yet

Listed so a reader does not mistake these for oversights.

**Migrations run after the new code unless you deploy the migrator first.** They
live in their own project, `Kvytok.MigrationService`, deployed as the `migrator`
Container Apps job and started by the azd `postdeploy` hook (`scripts/run-migrations.sh`,
or `.ps1` on Windows), which fails the deploy if the job does not succeed. A plain
`azd deploy` runs the hook after every service is deployed, so new API and worker
revisions are briefly live against the old schema. That is safe only if the new code
works against the old schema, and an additive migration is not enough to ensure it.
A new column the code writes breaks every write until the job finishes: EF inserts
every mapped column, so the `ClaimedAt` column on the outbox would have failed every
reservation. For such a change, deploy the migrator on its own first:

```sh
azd deploy migrator   # the new job image; the hook runs it while the apps keep the old code
azd deploy            # the apps, against the migrated schema; the hook runs the job again, a no-op
```

The hook fires after a single-service deploy too. This order relies on the old code
working against the new schema, which holds while new columns are nullable or have
defaults. A migration that breaks the old code (a rename, a drop, a new `NOT NULL`
column without a default) still needs expand-then-contract across two deploys.

**A lost publish is repaired only while the API is running.** Reserving writes its
messages to the outbox in the same transaction, then sends them right after the
commit. If that send fails, or the replica dies between commit and send, the rows
stay owed and the API's relay sends them on its next drain (every 10 seconds, once a
row is older than `Outbox__Lease`, 5 seconds here). Since the expiry is due at an absolute time, a late one is
simply delivered at once. The relay only runs while an API replica is up, so after
a crash the seat stays held until the next request of any kind wakes the API. To
check: `SELECT * FROM OutboxMessages WHERE PublishedAt IS NULL` should be empty
shortly after any request.

**No duplicate detection on the queue, and it must stay off.** The outbox can send a
message twice, and the worker absorbs that: every step is recorded under its message
id, so a second delivery is skipped. Turning detection on would not just move that
check to the broker; it would break retries. A failed step is retried as a delayed
copy of the message under the original id, 2, 4, 8 and 16 seconds later, and every
one of those falls inside the shortest detection window allowed (20 seconds). The
broker would drop each copy as a duplicate, so a failed step would be retried zero
times and simply vanish. (This note used to say the opposite; that was true before
retries became delayed copies.) `requiresDuplicateDetection` cannot be changed on an
existing queue, so turning it on would break retries until the queue is recreated.

**No CI deployment.** Deploys are run by hand from a workstation.
