# Hardening plan: rate limiting, single-instance limits, data cleanup

Status: **all three parts are built (part 3, retention, on branch `feature/retention-cleanup`).** Each of the three parts becomes its own small pull request (order at the end). This page is written so the choices can be explained: for each part there is the problem, the options, the choice and why, the tests and the risks.

Why now: the reminder loop works end to end, but three things are true today that would hurt in production (see "Known limits" in `README.md`):

1. Anyone can call `POST /auth/login` as often as they like (password guessing, cost).
2. Only one instance of each service may run. A second instance would send every reminder twice.
3. Some tables grow forever, and one of them (`inbound_messages`) holds patient message text, which is personal data.

---

## 1. Rate limiting

**Status: built** (`feature/rate-limiting`). Fatima's decisions replaced the first numbers below: login **5 per minute** per IP (was 10), signup **3 per hour** per IP (was 5); writes 60 per minute and reads 300 per minute per caregiver stay. The prescription upload limit is not part of this PR (Prescription has its own daily cap). What was built: `RateLimitingSetup` (one global limiter that picks the rule per request), `RateLimitingOptions` (config and validation), `ForwardedHeadersSetup` (known proxies only; the middleware is not added at all when both lists are empty, because ASP.NET Core would then trust every sender). The built-in limiter cannot take a `TimeProvider`, so tests that need a window to pass use a 1 second window through the test-only `RateLimitWindowOverride` service. A **fixed window allows up to 2 times the limit around a window edge** (the full limit at the end of one window and again at the start of the next); this is acceptable for login, whose real protection is the account lockout. The client key maps IPv4-mapped IPv6 to IPv4 and keys real IPv6 on the /64 network. Login and signup paths are matched without letter case and with or without a trailing slash (a reviewer found the slash bypass). A limit hit is logged at Information with the policy name only. Tests CA-148 to CA-168, WEB-109, WEB-110.

### Problem
No limit on any endpoint. Lockout after 5 failed logins protects one account, but not signup spam, a guessing attack over many accounts, or (later) the prescription upload that costs money per Gemini call.

### Choice
The ASP.NET Core built-in rate limiter (`AddRateLimiter` + `UseRateLimiter`). No Redis, no new package.

| Endpoint group | Key | Limit (config, not code) | Why |
|---|---|---|---|
| `POST /auth/login` | client IP | 10 per minute | slows password guessing |
| `POST /auth/signup` | client IP | 5 per hour | stops account spam |
| Other authenticated writes (`POST/PUT/DELETE` on patients, medicines, `POST /alerts/{id}/seen`) | caregiver id from the JWT `sub` claim | 60 per minute | one broken script cannot flood the database |
| Reads (`GET`) | caregiver id | 300 per minute | the dashboard polls every 15 s; limit is far above that |
| `POST /prescriptions` (when built) | caregiver id | 10 per hour and a daily cap | each call costs money (Gemini) |
| `POST /webhook` (Reminder) | **not limited** | - | Meta must always get 200; the signature check and the body-size limit already protect it |
| `/health/*` | not limited | - | probes |

- Fixed window per key, `429 Too Many Requests` with a `Retry-After` header and a short JSON body. The body never repeats the email or any input.
- All numbers live in configuration (`RateLimiting:Login:PerMinute`, ...), so they can be changed without a deploy of code. A value of 0 turns that limit off (needed for tests and local demos; the e2e test signs up and logs in several times).
- The dashboard shows a clear message for 429 ("Too many attempts, wait a minute").

### The one detail that is easy to get wrong: the client IP
Behind the AWS load balancer every request comes from the balancer's IP. If we key by `RemoteIpAddress` all users share one bucket and the first 10 logins of the minute lock everyone out. Fix: `UseForwardedHeaders` (`X-Forwarded-For`) with the **known proxy** configured (`ForwardedHeaders:KnownProxies` / network from the deployment). Never trust `X-Forwarded-For` from anyone else, otherwise an attacker can send a new fake IP on every request and never be limited. This setting goes into `docs/deployment-handoff.md` (names only) and is Fatima's deploy step.

### Limit of the built-in limiter
The counters live in memory of one process. With two Care instances each has its own counter (the effective limit doubles). That is acceptable for now (one instance). If more instances are needed, the counters must be shared (Redis); see part 2, option C.

### Tests
- Unit/API tests with a tiny limit (2 per window) and a fake `TimeProvider`: the 3rd call gets 429 and `Retry-After`; after the window it works again.
- A different IP / different caregiver has its own bucket.
- A spoofed `X-Forwarded-For` from an untrusted source does not change the bucket.
- Limit 0 = off.
- `POST /webhook` is never limited.

### Risks
- Wrong IP behind the balancer (above). Mitigation: documented setting plus a test.
- Limits too tight for a real family (several caregivers behind one home router share an IP for login). 10 per minute per IP is chosen to allow that; it is configurable.

---

## 2. Single-instance limits

### Problem
Today exactly one instance of Care and one of Reminder must run. Which parts break with two?

| Part | With 2 instances today | Fix |
|---|---|---|
| Reminder `ReminderScheduler` tick | both instances find the same due dose. The unique index on `dose_events (patient_id, scheduled_at)` stops a duplicate row, but both may still try to send the reminder | **A. Redis lock** around the whole tick (changed from a Postgres advisory lock, see below and ADR 003) |
| Reminder and Care `OutboxPublisher` | both read the same unsent rows and publish them twice | **B. `FOR UPDATE SKIP LOCKED`** when claiming a batch |
| Care `AlertRetryService` | each attempt is already claimed in the database first | nothing to do |
| Kafka consumers (Care and Reminder) | consumer groups give each partition to one member | nothing to do (idempotent handlers already exist) |
| Rate limiter counters | per instance | only with Redis (option C) |

### Options for the scheduler lock
- **A (original plan, NOT chosen). Postgres advisory lock.** At the start of a tick: `SELECT pg_try_advisory_lock(<fixed key>)`. If it returns false another instance runs this tick, so skip it. Release at the end (or let the connection close). No new technology, works with the database we already have, survives a crashed instance (the lock goes away when its connection ends).
- **B. Redis lock (CHOSEN by Fatima, built).** It is in the product plan (`docs/architecture.md` section 4), can later share rate-limit counters, and expires by itself if an instance dies. See `docs/decisions/003-redis-scheduler-lock.md`.
- C. Leader election in Aspire/Kubernetes. Too much for this project.

The architecture document says: scheduler lock = Redis lock around the whole tick, fail-open (ADR 003).

### Outbox claim
Change the publisher query to claim rows inside a short transaction:
`SELECT ... FROM outbox_messages WHERE sent_at IS NULL ORDER BY created_at LIMIT n FOR UPDATE SKIP LOCKED`.
A second instance skips rows the first one holds. Publish, set `sent_at`, commit. Trade-off: a crash after Kafka accepted but before commit publishes the row again. That is at-least-once, which the consumers already handle (`processed_events`).
Note the per-patient order: with `SKIP LOCKED` two instances can publish two events of the same patient in the other order. Reminder's staleness rule (`OccurredAt`) already ignores an older snapshot, so this is safe for the patient and schedule events. `DoseTaken` / `DoseMissed` in Care keep their "Taken beats Missed" rule.

### Tests
Two scheduler instances and two publishers on one real database (Testcontainers):
- each due dose is reminded exactly once;
- each outbox row is published exactly once (fake producer counts);
- when the instance holding the lock stops, the other takes over on the next tick.

### Risks
- A held advisory lock must use one dedicated connection for the whole tick; with connection pooling a lock can "stay behind" on a pooled connection. Mitigation: take and release it on the same open connection inside one `using` block.
- Long ticks (slow Meta) hold the lock longer; ticks are already bounded by the 10 s send timeout and the cap per tick.

---

## 3. Data cleanup (retention)

### Problem
No row is ever deleted. Tables grow, and `inbound_messages` keeps what patients typed, longer than needed.

### Choice
One small background job per service (`RetentionService`), config section `Retention:*`, deleting old rows in batches (1000 per tick, then wait) using the indexed timestamp column, so it never holds a long lock.

| Table (service) | Keep | Reason |
|---|---|---|
| `outbox_messages`, sent rows (both) | 7 days | already in Kafka; only useful for debugging |
| `processed_events` (both) | 30 days | **must be longer than the Kafka topic retention**, otherwise an old redelivered event would be applied twice |
| `inbound_messages` (Reminder) | 30 days | patient message text is personal data; needed only to debug and to dedupe webhook retries (Meta retries for a short time) |
| `dose_status` (Care) | 90 days | only today's screen needs it; a later 7-day adherence view needs far less than 90 days |
| `caregiver_alerts` (Care) | 180 days | alert history screen |
| `dose_events` (Reminder) | **kept** | this is the adherence history |
| patients, schedules, medicines | kept | master data |

Each job can be turned off (`Retention:Enabled=false`) and each period changed. The periods were confirmed by Fatima (see Decisions).

### Privacy note
Deleting old inbound text is the main reason to do this: less personal data stored for less time. When "delete a prescription" and a hard patient delete come later, they will follow the same idea.

### Tests
Fixed `TimeProvider`: rows older than the period are deleted, newer rows stay, unsent outbox rows are never deleted, batch size is respected (more rows than one batch need several ticks), disabled = nothing deleted, the job survives a database error and tries again.

### Risks
- A too-short `processed_events` period causes duplicate effects after a Kafka replay. Mitigation: the period is documented next to the topic retention in `docs/deployment-handoff.md`.
- Deleting in one big statement locks the table. Mitigation: batches.

---

## Order of work (small PRs)

1. `feature/rate-limiting` (Care first; Reminder only needs it for no endpoint, since the webhook stays unlimited).
2. `feature/single-instance-safety`: outbox `SKIP LOCKED`, then scheduler advisory lock, with the two-instance tests.
3. `feature/retention-cleanup`.

None of these is on the critical path for the 8 Dec deadline demo (already reached); they matter before real users and before running more than one instance. Prescription (F4) is built first as agreed; these three follow, or earlier if Fatima prefers.

## Decisions (made by Fatima)
- **Retention periods:** the proposal in part 3 is kept (including 30 days for `inbound_messages`).
- **Rate-limit numbers:** stricter than the proposal: login 5 per minute, signup 3 per hour (see part 1).
- **Scheduler lock: Redis** (not the Postgres advisory lock proposed in part 2). Part 2 is written with the advisory lock as the first idea; when part 2 is built it uses Redis for the scheduler lock instead (Redis is then added to the AppHost and `docs/deployment-handoff.md`), and the outbox claim still uses `FOR UPDATE SKIP LOCKED`. With Redis in place, the rate-limit counters could also be shared later; that is not needed while there is one Care instance.

---

## Part 2 as built (single-instance safety, branch `feature/single-instance-safety`)

- **Scheduler lock = Redis** (`ISchedulerLock`, `RedisSchedulerLock`, `NoSchedulerLock` in `Features/SendReminders/`). `SET key token NX PX ttl`, release by a Lua compare-and-delete (only the owner token deletes). The whole tick runs only while the lock is held, for at most 80% of the time to live (a linked cancellation token; one Warning when a tick is cut, the unfinished doses stay Pending and the next tick continues inside the grace window). A tick whose lock is held by another instance is skipped with a debug log; after 3 such ticks in a row one Warning. Time to live `Reminder:LockSeconds` (default 60, minimum 10). The key is `dawaisehat:<environment>:reminder:scheduler-lock`.
- **Fail-open decision:** if Redis is configured but cannot be reached (error, or the 2 second command timeout), the scheduler runs the tick anyway (first failure Warning, repeats Debug, one Information when Redis is back). Reason: a missed medicine reminder is worse than a possible duplicate message. **The unique index on `dose_events` only prevents a duplicate dose ROW, not a duplicate WhatsApp message**: if Redis fails open or the lock expires mid-tick with several instances running, a reminder can be sent twice. Redis is therefore NOT part of `/health/ready`.
- **No `ConnectionStrings:redis` = no lock** (one warning at start): run ONE Reminder instance. A malformed connection string stops the app at start.
- **Outbox publishers (Care and Reminder):** the batch is claimed with `SELECT ... FOR UPDATE SKIP LOCKED` in one transaction (oldest first, batch of 20, attempts counted, the batch stops at the first producer failure, payloads never logged). The Kafka producers now give up after 15 s (`MessageTimeoutMs`), so a down Kafka holds the row locks for about 15 s, not 5 minutes. A crash after Kafka accepted a message but before the commit publishes the **whole batch (up to 20 events) again**, and the attempt counts of that batch roll back; the readers skip events they saw. Order across instances is not guaranteed; the readers cope (Reminder ignores an older snapshot: RM-100, RM-122; Care lets Taken beat Missed: CA-121).
- **Still one instance only:** the rate limiter counters (per process). The retention job is safe with several instances (part 3).
- **Tests:** RM-102 to RM-122 and CA-169 to CA-171 (see `docs/testing/test-plan.md`), including a real Redis container and two schedulers / two publishers on one real database.

---

## Part 3 as built (data cleanup, branch `feature/retention-cleanup`)

- **One `RetentionService` per service** (`Features/Retention/` in Care and in Reminder; copied on purpose, like the other jobs). A hosted service that runs at start and then every `Retention:IntervalMinutes` (default 60). Started only when the service has its database connection string and `Retention:Enabled` is not `false`.
- **Periods kept as proposed** (Fatima's decision): sent `outbox_messages` 7 days (`OutboxSentDays`), `processed_events` 30 days (`ProcessedEventsDays`), Reminder `inbound_messages` 30 days (`InboundMessagesDays`, by `received_at`), Care `dose_status` 90 days (`DoseStatusDays`, by `scheduled_at`: a dose is old by the time it was due, not by the time Care last touched the row) and `caregiver_alerts` 180 days (`AlertsDays`, by `created_at`). **`0` = never delete that table.** A negative number, `IntervalMinutes` or `BatchSize` below 1 stops the start. Never touched: `dose_events`, patients, schedules, schedule versions, medications, caregivers, and outbox rows that are not sent yet.
- **Rule checked at start: `ProcessedEventsDays` must be 0 or longer than `Retention:KafkaRetentionDays`** (new setting, default 7 = the Kafka default, minimum 1). If `processed_events` forgot an id while Kafka could still deliver that event, it would be applied twice. The app cannot read the real topic setting, so set `KafkaRetentionDays` (and `ProcessedEventsDays`) yourself if the topic keeps messages longer. The check also runs with `Enabled=false`. Second walls (safety net, not a reason to shorten): Reminder ignores an older schedule snapshot (`schedule_versions`), Care has a unique `source_event_id` on alerts.
- **Reminder `InboundMessagesDays` must be 0 or at least 8:** the unique `whatsapp_message_id` is the wall against Meta delivering the same webhook again, so the row must outlive Metas retries.
- **Alerts are deleted by age only:** a `caregiver_alerts` row older than 180 days goes, seen or not, sent or not (an unsent one is dead after 24 hours of retries anyway). Test CA-172.
- **How it deletes:** `DELETE ... WHERE ctid = ANY(ARRAY(SELECT ctid ... WHERE <time> < cutoff ORDER BY <time> LIMIT <batch> FOR UPDATE SKIP LOCKED))`, repeated until a batch is not full, at most 20 batches per table and run (the next run continues). Cutoff = now (from `TimeProvider`) minus the days. `SKIP LOCKED` means a second instance never waits for, or deletes twice, the rows the first one is deleting, so several instances are safe. Table and column names are fixed in code (`ExtraCondition` is constants only, never user input); only the cutoff and the batch size are SQL parameters. Using `ctid` is safe because `FOR UPDATE` locks the chosen rows, so they cannot move before the delete; it needs PostgreSQL 14 or newer. When a table hits the cap of 20 batches, one Information line says so (table and counts only).
- **Failures:** each table is tried separately; a failure is logged as `Retention failed for <table> (<ExceptionType>)` (no row data, no connection details) and the job tries again at the next interval. It never stops the host.
- **Indexes (migration `AddRetentionIndexes` in both services, indexes only, reversible):** `processed_events(processed_at)`, partial `outbox_messages(sent_at) WHERE sent_at IS NOT NULL`; Reminder `inbound_messages(received_at)`; Care `dose_status(scheduled_at)` (the primary key starts with the patient, so it cannot serve a time-only delete) and `caregiver_alerts(created_at)`. The Care alerts index is declared with a name (`HasIndex(x => x.CreatedAt, "ix_caregiver_alerts_created_at")`) because the partial `ix_caregiver_alerts_unsent` is already on the same column, and EF merges two unnamed indexes on one column into one. The EF snapshot `ProductVersion` changing from 10.0.13 to 10.0.16 is tooling noise (a newer EF runtime wrote it), not a model change. The first generated migration wrongly renamed the partial index; it was regenerated and `has-pending-model-changes` is clean.
- **Tests:** CA-172 to CA-182 and RM-123 to RM-133 (see `docs/testing/test-plan.md`), real PostgreSQL, fixed clock.
- **Not covered:** Prescription (`Draft` rows, own cleanup, a later task); Kafka topic retention itself (set in the broker); counters of the rate limiter. A very large first run (millions of rows) takes many runs (20,000 rows per table per hour at the defaults); raise `BatchSize` or lower `IntervalMinutes` once if a backlog exists.
