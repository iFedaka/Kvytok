// Payments under lost acknowledgements. Run through tests/load/lost-ack.sh, which turns the
// worker's fault injection on first: while it is on, the worker commits each message's step and
// then drops the ack, so the broker delivers the message again, SKIP times in all.
//
// SEATS virtual users each reserve their own seat and pay for it. Every second payment is sent twice
// under the same reference, so the same message id is also published twice. What this script checks is
// what the Api can show: every seat ends Booked. That alone would pass on a worker that applied a
// message more than once, since confirming twice changes nothing; the exact-once check is the count of
// confirmations in the worker's log, which lost-ack.sh makes.
//
//   k6 run -e RUN_ID=0123 -e SEATS=100 tests/load/lost-ack.js

import http from 'k6/http';
import { check, fail, sleep } from 'k6';
import { Counter } from 'k6/metrics';

const BASE_URL = (__ENV.BASE_URL || 'https://api.agreeablebay-afb9f153.swedencentral.azurecontainerapps.io').replace(/\/$/, '');
const SEATS = parseInt(__ENV.SEATS || '100', 10);
// in every payment reference, so the log lines of this run can be told from any other
const RUN_ID = __ENV.RUN_ID || String(Date.now());
const DRAIN_TIMEOUT_S = parseInt(__ENV.DRAIN_TIMEOUT_S || '180', 10);

const paymentsSent = new Counter('payments_sent');
const unexpected = new Counter('lost_ack_unexpected');

export const options = {
    scenarios: {
        pay: { executor: 'per-vu-iterations', vus: SEATS, iterations: 1, maxDuration: '2m' },
    },
    setupTimeout: '5m',
    thresholds: {
        lost_ack_unexpected: ['count==0'],
        checks: ['rate==1'],
    },
};

const json = { headers: { 'Content-Type': 'application/json' }, timeout: '60s' };

export function setup() {
    // scale-to-zero on the Api and on serverless SQL: wait the cold start out first
    const deadline = Date.now() + 4 * 60 * 1000;
    let warm = false;
    while (!warm && Date.now() < deadline) {
        warm = http.get(`${BASE_URL}/`, { timeout: '90s' }).status === 200;
        if (!warm) sleep(5);
    }
    if (!warm) fail('api did not become ready within 4 minutes');

    const res = http.post(`${BASE_URL}/events`, JSON.stringify({
        name: `k6 lost ack ${RUN_ID}`,
        startsAt: new Date(Date.now() + 30 * 24 * 3600 * 1000).toISOString(),
        seatCount: SEATS,
    }), json);
    if (res.status !== 201) fail(`create event: ${res.status} ${res.body}`);
    return { eventId: res.json('eventId') };
}

export default function (data) {
    const reserved = http.post(`${BASE_URL}/events/${data.eventId}/reservations`,
        JSON.stringify({ seatNumber: __VU, holderEmail: `payer${__VU}@example.com` }), json);
    if (reserved.status !== 201) {
        unexpected.add(1);
        console.error(`VU ${__VU}: reserve ${reserved.status} ${(reserved.body || '').slice(0, 200)}`);
        return;
    }

    // the hold lasts 30 seconds in the deployed environment: pay at once
    const reference = `la-${RUN_ID}-${__VU}`;
    const sends = __VU % 2 === 1 ? 2 : 1;
    for (let i = 0; i < sends; i++) {
        const paid = http.post(`${BASE_URL}/reservations/${reserved.json('reservationId')}/payments`,
            JSON.stringify({ paymentReference: reference }), json);
        if (paid.status === 202) {
            paymentsSent.add(1);
        } else {
            unexpected.add(1);
            console.error(`VU ${__VU}: pay ${paid.status} ${(paid.body || '').slice(0, 200)}`);
        }
    }
}

export function teardown(data) {
    // wait for the worker to get through the redeliveries; each seat turns Booked on the first
    const deadline = Date.now() + DRAIN_TIMEOUT_S * 1000;
    let booked = 0;
    let free = SEATS;
    while (Date.now() < deadline) {
        const ev = http.get(`${BASE_URL}/events/${data.eventId}`, json);
        if (ev.status === 200) {
            const seats = ev.json('seats');
            booked = seats.filter(s => s.status === 'Booked').length;
            free = ev.json('freeSeatCount');
            if (booked === SEATS) break;
        }
        sleep(3);
    }
    console.log(`seats booked: ${booked} of ${SEATS}, free: ${free}`);
    check(null, {
        'every seat is Booked': () => booked === SEATS,
        'no seat is Free': () => free === 0,
    });
}
