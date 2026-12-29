# ADR 003: Redis lock for the Reminder scheduler

Status: Accepted · Date: 26 Dec 2026 · Owner: Fatima

## Context

The Reminder scheduler wakes up every 30 seconds, finds the doses that are due and sends the WhatsApp reminders. Today exactly one Reminder instance may run. With two instances both would find the same due dose. The unique index on `dose_events (patient_id, scheduled_at)` stops a second dose **row**, but it does **not** stop the second WhatsApp **message**: both instances can send before either one marks the dose as reminded, so the patient would get it twice (see `docs/hardening-plan.md`, part 2). We need a way to let only one instance run a tick at a time.

## Decision

1. **A Redis lock around the whole tick.** At the start of a tick the instance runs `SET key token NX PX ttl`: it sets the key only if it does not exist, and the key expires by itself after `Reminder:LockSeconds` (default 60, at least 10). The whole tick (creating doses, sending, second reminders, Missed, welcome) runs only while the lock is held. If the lock is taken by another instance, the tick is skipped quietly (debug log). The key includes the environment name (`dawaisehat:<environment>:reminder:scheduler-lock`) so environments that share one Redis never block each other; it holds no patient data.
2. **Release only by the owner.** The token is a random value per tick. The release is a small Lua script: delete the key only if it still holds our token. Otherwise an instance that was slow, whose lock had already expired, could delete the lock of the instance that took over. A failing release is logged at Debug only (the lock expires by itself).
3. **The tick has a time budget of 80% of the lock time to live** (48 s with the default). A linked cancellation token ends the tick when the budget is over, so a slow Meta call cannot keep a tick running after the lock has expired. The tick stops at its next database call (a send that has already started is not interrupted; the Meta client has its own 10 s timeout), the lock is released and **one Warning** is logged (seconds only). Doses that were not handled stay `Pending` with `reminders_sent = 0` (a dose row is created and marked reminded one dose at a time, and the scheduler picks every due dose of the grace window again), so the next tick handles them as long as they are still inside the 10 minute grace window. To keep this safe the "mark as reminded" write after a successful send is NOT cancelled by the budget: a cut between send and mark would make the next tick send the same reminder again. The send itself is unchanged.
4. **Fail-open.** If Redis is configured but cannot be reached (error or a 2 second timeout), the instance runs the tick anyway. A missed medicine reminder is worse than a possible duplicate message. **Honest limit:** the unique index on `dose_events` only prevents a duplicate dose row. If Redis fails open, or the lock expires in the middle of a tick, a second instance can send the same WhatsApp reminder again. With one instance nothing changes. Logging: the first failure is a Warning (error type only), repeated failures are Debug, and one Information line says when Redis works again.
5. **"Held" is logged once.** If another instance holds the lock for 3 or more ticks in a row, one Warning is logged (not every tick). After a restart, or after a `SET` that timed out on our side but succeeded in Redis, the instance may find its own old lock and skip about two ticks (60 s ttl, 30 s tick) until the ttl runs out. That is accepted: a reminder is delayed by at most about a minute, and the grace window is 10 minutes.
6. **No `ConnectionStrings:redis` = no lock.** Without it the scheduler runs as before (single-instance mode) and logs one warning at start. **Without Redis only ONE Reminder instance may run.** A malformed connection string stops the app at start (it is parsed when the services are registered). The connection is made on first use, and a failed connect is not remembered, so the next tick tries again.
7. **The outbox publishers use the database, not Redis.** Both outbox publishers (Care and Reminder) claim their batch with `SELECT ... FOR UPDATE SKIP LOCKED` in one transaction. The row locks are "short" only because the Kafka producer gives up after 15 seconds (`MessageTimeoutMs = 15000`; the default is 5 minutes) and the batch stops at its first failure, so a down Kafka costs at most about 15 s per poll. A crash after Kafka accepted a message but before the commit publishes the **whole batch (up to 20 events) again** and the attempt counts of that batch roll back too (at-least-once). With several instances the order of events across instances is not guaranteed; the readers cope: Reminder ignores an older snapshot (RM-100, RM-122), Care lets Taken beat Missed in either order (CA-121).

## Why Redis and not a PostgreSQL advisory lock

The first plan chose `pg_try_advisory_lock`. Fatima decided on Redis instead:

- Redis is already in the product plan (`docs/architecture.md` section 4: scheduler lock and duplicate-webhook check) and in the Aspire setup, so it is a planned part of the system, not a new technology.
- Later it can also share the rate-limit counters between several Care instances (hardening plan, part 1) and the duplicate-webhook check.
- A Redis lock has a time to live: if an instance dies in the middle of a tick the lock goes away by itself. An advisory lock needs a dedicated database connection kept open for the whole tick and can stay behind on a pooled connection.

Trade-off: Redis is one more thing to run (a container locally, ElastiCache in production) and the lock is only as strong as one Redis node (no Redlock).

## Alternatives considered

| Option | Why not chosen |
|---|---|
| PostgreSQL advisory lock | Works and needs nothing new, but Fatima chose Redis (above) |
| Fail-closed (skip the tick when Redis is down) | A Redis outage would stop all medicine reminders; unacceptable for a safety feature |
| Leader election (Kubernetes) | Too much for this project |
| Redlock over several Redis nodes | One node is enough for this; the cost of a rare duplicate message is low |

## What Redis is NOT used for yet

Only this one lock. No cache, no duplicate-webhook check, no rate-limit counters, no sessions. Care and Prescription do not use Redis. Redis is not part of `/health/ready`: because the scheduler fails open, a Redis outage must not take the service out of the load balancer.

## Consequences and risks

- A rare duplicate WhatsApp reminder is possible when Redis fails open with several instances, or when a tick outlives the lock (the 80% budget makes that unlikely; a Meta call that is already running is bounded by its own 10 s timeout, so the budget plus one call stays below the 60 s ttl).
- After a restart a reminder can be delayed by about one minute (point 5).
- Production needs a Redis (container or ElastiCache) and the setting `ConnectionStrings__redis` (see `docs/deployment-handoff.md`).
