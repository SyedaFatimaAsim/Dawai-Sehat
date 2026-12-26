# ADR 003: Redis lock for the Reminder scheduler

Status: Accepted · Date: 26 Dec 2026 · Owner: Fatima

## Context

The Reminder scheduler wakes up every 30 seconds, finds the doses that are due and sends the WhatsApp reminders. Today exactly one Reminder instance may run. With two instances both would find the same due dose. The unique index on `dose_events (patient_id, scheduled_at)` stops a second dose row, but both instances could still send the message, so the patient would get it twice (see `docs/hardening-plan.md`, part 2). We need a way to let only one instance run a tick at a time.

## Decision

1. **A Redis lock around the whole tick.** At the start of a tick the instance runs `SET key token NX PX ttl`: it sets the key only if it does not exist, and the key expires by itself after `Reminder:LockSeconds` (default 60, at least 10, and it must be longer than the longest expected tick). The whole tick (creating doses, sending, second reminders, Missed, welcome) runs only while the lock is held. If the lock is taken by another instance, the tick is skipped quietly (debug log only).
2. **Release only by the owner.** The token is a random value per tick. The release is a small Lua script: delete the key only if it still holds our token. Otherwise an instance that was slow, whose lock had already expired, could delete the lock of the instance that took over.
3. **Fail-open.** If Redis is configured but cannot be reached (error or a 2 second timeout), the instance logs a Warning (error type only) and runs the tick anyway. A missed medicine reminder is worse than a rare duplicate message, and the unique index on `dose_events` still prevents duplicate dose rows. The price: while Redis is down and several instances run, a patient can get a reminder twice. With one instance nothing changes.
4. **No Redis setting = no lock.** Without `ConnectionStrings:redis` the scheduler runs as before (single-instance mode) and logs one warning at start.
5. **The outbox publishers use the database, not Redis.** Both outbox publishers (Care and Reminder) claim their batch with `SELECT ... FOR UPDATE SKIP LOCKED` in a short transaction. This needs no extra infrastructure and the claim is as safe as the commit itself.

## Why Redis and not a PostgreSQL advisory lock

The first plan chose `pg_try_advisory_lock`. Fatima decided on Redis instead:

- Redis is already in the product plan (`docs/architecture.md` section 4: scheduler lock and duplicate-webhook check) and in the Aspire setup, so it is a planned part of the system, not a new technology.
- Later it can also share the rate-limit counters between several Care instances (hardening plan, part 1) and the duplicate-webhook check.
- A Redis lock has a time to live: if an instance dies in the middle of a tick the lock goes away by itself. An advisory lock needs a dedicated database connection kept open for the whole tick and can stay behind on a pooled connection.

Trade-off: Redis is one more thing to run (a container locally, ElastiCache in production) and the lock is only as strong as one Redis node (no Redlock). That is acceptable here because the second safety net, the unique index, is in the database.

## Alternatives considered

| Option | Why not chosen |
|---|---|
| PostgreSQL advisory lock | Works and needs nothing new, but Fatima chose Redis (above) |
| Fail-closed (skip the tick when Redis is down) | A Redis outage would stop all medicine reminders; unacceptable for a safety feature |
| Leader election (Kubernetes) | Too much for this project |
| Redlock over several Redis nodes | The unique index already protects the data; one node is enough |

## What Redis is NOT used for yet

Only this one lock. No cache, no duplicate-webhook check, no rate-limit counters, no sessions. Care and Prescription do not use Redis. Redis is not part of `/health/ready`: because the scheduler fails open, a Redis outage must not take the service out of the load balancer.

## Consequences and risks

- If a tick takes longer than `Reminder:LockSeconds`, the lock expires while the first instance still works and a second instance may start a tick. Mitigation: the ttl default (60 s) is far above a normal tick, each Meta call times out after 10 s and a tick sends at most a few messages; the unique index and the claim in the database still apply.
- Fail-open means a rare duplicate reminder while Redis is down and several instances run.
- Production needs a Redis (container or ElastiCache) and the setting `ConnectionStrings__redis` (see `docs/deployment-handoff.md`).
