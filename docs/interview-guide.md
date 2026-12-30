# Dawai Sehat: interview guide

A study guide for explaining this project in a technical interview. It is not a replacement for the code or for `README.md` and `docs/architecture.md`; it tells you **what to say, why each choice was made, and which questions to expect**. Read the code paths named here once before the interview, so you can open them if asked.

State of the project (30 Dec 2026): everything planned for the 8 Dec deadline and the extended Prescription feature is merged: the reminder loop, caregiver alerts, dashboard, patient edit/archive, UI polish, the Prescription service (photo upload and reading, catalog matching, confirm step and dashboard screen), rate limiting in Care, the Redis scheduler lock with outbox `SKIP LOCKED`, and retention cleanup. What is not built is listed in section 12. Say this plainly; naming the limits is a strength, not a weakness.

---

## 1. The 30-second pitch

> Dawai Sehat is a WhatsApp medicine reminder for elderly patients in Pakistan. The patient installs nothing: she gets a Roman Urdu WhatsApp message at dose time and replies "le li". If she does not answer, she is reminded once more, and then her family caregiver is alerted on WhatsApp and on a small web dashboard. It is built as .NET 10 microservices (Care and Reminder, plus a Prescription service in progress) that talk through Kafka with a transactional outbox, with PostgreSQL per service, a React dashboard, and a lot of tests, including a real-browser end-to-end test.

The **why**: older people use WhatsApp far more than apps, and the family is often in another city and does not know if a dose was missed. A missed dose of blood pressure or diabetes medicine is a real harm, so reliability and safety rules drive every design choice.

The **limit you state yourself**: it is not a medical device, gives no medical advice, and only follows the schedule a caregiver entered.

## 2. The system in one picture

```
Caregiver -> React dashboard -> Care service (care_db) --outbox--> Kafka care.patients / care.medications --> Reminder service (reminder_db)
Patient <-> WhatsApp (Meta Cloud API) <-> Reminder service (webhook + scheduler)
Reminder --outbox--> Kafka doses (DoseTaken, DoseMissed, PatientUnwell) --> Care service (alerts, dose status, "today" screen)
Care --> WhatsApp templates to the caregiver
Prescription service (prescription_db with pgvector): catalog, embeddings, upload, reading, matching, confirm
```

Three services, because they change and fail for different reasons (ADR 001): Care is ordinary CRUD, Reminder must send reliably every tick even if Care is down, Prescription is slow and depends on an external AI model. **A failure in AI must never stop a reminder.**

## 3. How a dose travels (the story to tell)

Walk through this one path; it touches almost every concept.

1. **Caregiver adds a patient and a medicine** in the dashboard. Care saves them and, in the **same database transaction**, writes an event row to its `outbox_messages` table (`PatientRegistered`, `MedicationScheduleChanged`).
2. A background **OutboxPublisher** reads unsent rows and publishes them to Kafka, then marks them sent.
3. **Reminder consumes** the events (consumer group `reminder`) and fills its own copy of the data (`patients`, `patient_schedules`). Duplicates are skipped through `processed_events`; an older snapshot never overwrites a newer one. The offset is committed manually, only after the database transaction succeeded.
4. **The scheduler** (a background job, a tick every 30 s) asks a pure domain class, `DueDoseCalculator`, which doses are due now (local time in the patient's time zone converted to UTC, weekdays, start/end date, a 10 minute grace window, no late catch-up). It inserts one `dose_events` row per patient and time (a unique index makes it safe) and sends the approved WhatsApp template `dose_reminder`.
5. **The patient replies.** Meta calls `POST /webhook`; Reminder checks the **signature** (HMAC with the app secret), stores the message (unique message id, `INSERT ... ON CONFLICT DO NOTHING`), answers 200 fast, and the **rule-based `ReplyParser`** turns the text into Taken, Later, NotTaken, Unwell or Unknown. A guarded `UPDATE ... WHERE status = 'Pending'` marks the dose Taken.
6. **No answer:** after 30 min a second reminder; after 30 more the dose becomes `Missed` and a `DoseMissed` outbox row is written in the same transaction.
7. **Care consumes** `DoseMissed`, saves a `caregiver_alerts` row (unique per source event), and only then sends the WhatsApp template to the caregiver. A failed send is retried by `AlertRetryService` (max 5 attempts, alerts younger than 24 h).
8. The **dashboard** shows today's doses (Taken, Missed, Waiting, Upcoming, "No record") and the alert, which the caregiver can mark seen.

**Unwell reply:** the patient gets a fixed safety message **first** ("call 1122 in an emergency", no advice), and the caregiver is alerted afterwards. A failing outbox never blocks the safety message.

## 4. The key decisions, each with a reason

Learn these as "decision, reason, trade-off". They are the heart of the interview.

| # | Decision | Reason | Trade-off / honest limit |
|---|---|---|---|
| 1 | **Microservices with a database per service** (ADR 001) | Independent failure and change; shows distributed-systems skills | More moving parts than a monolith; small team cost. Services never read each other's database |
| 2 | **Transactional outbox** | A change and its event are saved atomically, so an event is never lost when Kafka is down | At-least-once: duplicates are possible, so consumers must be idempotent |
| 3 | **Idempotent consumers** (`processed_events`, unique indexes) | Safe under redelivery and parallel requests; the **database is the single judge** | Tables grow, so a retention job deletes old rows (7 / 30 / 90 / 180 days, never `dose_events`) |
| 4 | **Snapshot events** (`MedicationScheduleChanged` holds all current medicines) | A late or repeated event cannot leave Reminder with half a schedule | Slightly larger messages |
| 5 | **Guarded UPDATE** `WHERE status='Pending'` | When a reply and the Missed timer race, exactly one wins, in the database, no code locks | Only works because the status is the guard |
| 6 | **Rules, not AI, for reply parsing** | Predictable, testable, no cost; unwell wins over every other meaning; if unsure, ask a plain question | Needs a word list; Urdu STOP words wait for review |
| 7 | **Safety messages are independent** of the dashboard and outbox | Medicine safety first | Rare lost alert in a crash between two writes (documented) |
| 8 | **Times as UTC `timestamptz`, shown in Asia/Karachi**; medicine times are local wall-clock in the patient's zone, converted with IANA zones | Correct across daylight-saving zones and servers anywhere | Conversion code must be tested (it is) |
| 9 | **Fake WhatsApp sender** (`WhatsApp:UseFake`) | Runs without Meta; CI never calls real services | Real Meta needs a manual check (done once, 14 Dec 2026) |
| 10 | **Pure `Domain/` classes** (DueDoseCalculator, ReplyParser, DayPlan, CatalogCsv) with no EF/HTTP | Unit-testable in milliseconds | Some code is copied between services on purpose (services share only `Contracts`) |
| 11 | **Archive, not delete, for patients** | Keeps history and alerts; stops reminders | A number stays reserved; documented limit |
| 12 | **Redis scheduler lock** (fail-open) plus **`SKIP LOCKED`** for the outbox (ADR 003) | Several instances stay safe; if Redis is down a reminder is still sent (a missed reminder is worse than a rare duplicate) | A duplicate WhatsApp message is possible if the lock expires or Redis is down; the unique index only prevents a duplicate dose row |

## 5. Care service (what to say)

- **Identity and JWT:** ASP.NET Core Identity (`Caregiver` in `caregivers`), access tokens, lockout after 5 failures, signing key validated at start (min 32 chars). Another caregiver's patient returns **404, not 403**, so ids cannot be probed. The caregiver id comes **only from the JWT `sub` claim**, never from the request.
- **Patients and medicines:** ownership checked in the query; WhatsApp number unique across patients (409, also under a race because the unique index decides, no "is it free?" check first); max 30 medicines; instructions are a fixed set.
- **Edit/archive (PR #27):** `PUT`, `archive`, `restore`; every change takes a per-patient row lock (`SELECT ... FOR UPDATE`, `PatientLock`) and republishes `PatientRegistered` with a **new `OccurredAt`** so Reminder's staleness rule accepts it. No new event type. A found bug: restoring after a long time could produce a stale Missed alert, so Missed is age-bounded to 2 hours.
- **Alerts (`Features/Alerts/`):** consumer + handler + retry; one transaction records `processed_events` and the alert; the WhatsApp send happens after the commit; `whatsapp_sent_at` set only on success.
- **Today screen (`Features/Today/`, `Domain/DayPlan`):** merges schedule with `dose_status`. **"No record" is deliberately neutral, not "Missed"**: a lost event or Reminder being down must not look like a missed dose.
- **CORS:** explicit origins, `*` refused, no credentials. **A real bug found by the browser test:** PUT was missing from the allowed methods after the edit feature; backend tests cannot see CORS, only the Playwright run did.

## 6. Reminder service (what to say)

- **Scheduler** (`Features/SendReminders/ReminderScheduler.cs`): per-patient loop, one failing patient never blocks others; failed sends retried inside the grace window; opted-out and inactive patients skipped.
- **Follow-up:** second reminder after 30 min (`reminders_sent = 2`), Missed after 30 more; timers are configuration (short ones for demos).
- **Welcome message (PR #26):** the approved `welcome_consent` template is sent once per new patient, **after all dose work of the tick** and for at most 5 patients per tick, so it can never delay a dose reminder. The attempt is claimed with a guarded UPDATE (compare-and-swap on `welcome_attempts`), max 5 attempts. A reviewer found a real issue here (slow Meta call could delay a reminder); fixing it is a good story about review.
- **Webhook:** signature check (fails closed without a secret), duplicate-safe, logs counts only. Text is **data, never an instruction**.
- **Reply handling:** `ReplyHandler` updates the newest Pending dose of the last 2 hours; fixed Roman Urdu answers live in `ReplyTexts.cs`; `STOP` (and Roman/Urdu words such as `band karo`; a bare "band" is deliberately not one) sets `opted_out_at`; `START` (or `shuru`) clears it, only from the patient's own message, with a guarded UPDATE; `welcomed_at` is never reset, so no second welcome.
- **Retry of failed reply handlers:** the webhook stores the message first and answers 200. Columns `handled_at`, `handle_attempts`, `last_attempt_at` say whether the handler finished. If it threw, a background sweeper (`ReplyRetryService`) runs the same handler again (max 5 tries, not older than 60 minutes, not before 2 minutes so it does not race the webhook). One guarded `UPDATE ... FOR UPDATE SKIP LOCKED` claims a message, so two instances never take the same one. Say it honestly: this is at-least-once, so a retry can repeat the fixed answer; an unwell message is retried because a missing safety answer is worse than a repeated one. Honest window: dose replies older than 10 minutes are ignored by the handler, so only unwell replies are really retried for the full 60 minutes; a retried unwell reply can create a second caregiver alert; deploy by stopping old instances before the migration.

## 7. Dashboard (`web/`)

React + TypeScript + Vite, plain CSS (design tokens in `tokens.css`), no router or UI library on purpose. One API client (`src/api.ts`); token in memory and `sessionStorage`; 401 returns to login; all text rendered as plain text (no `dangerouslySetInnerHTML`). Polling uses a recursive `setTimeout` with a **stale-response guard** (a request counter) so a slow old response cannot overwrite a newer one. Status is shown with text **and** an icon, not colour alone; AA contrast was calculated; focus styles, reduced motion, 390 px and 1280 px checked with screenshots.

## 8. Prescription service (AI part, be careful and honest)

Goal: the caregiver photographs a prescription; AI reads it; each name is checked against a trusted medicine catalog (RAG); **the caregiver confirms every item**; nothing becomes a real medicine automatically.

Built so far:

- **Skeleton (PR #31, ADR 002):** own database `prescription_db` with `vector` (pgvector) and `pg_trgm`; tables `medicine_catalog`, `prescriptions`, `prescription_items`, `extraction_runs` (**never stores prescription content**); JWT validation with the same settings as Care; CHECK constraints (image size 1..5 MB, size matches the bytes, status values, confidence 0..1).
- **Catalog and embeddings (PR #32):** 194 medicines in a CSV (drafted from general knowledge, **not medically reviewed; say so**), strict loader, idempotent `--seed-catalog`, a fake generator (letter trigrams, for tests) and a Gemini generator (REST, key in a header only, never in logs). `embedding_model` column so changing the generator re-embeds automatically.
- **Manually verified with the real Gemini:** 768-dimension embeddings, and a drawn test prescription was read correctly. **Not verified:** real handwritten Pakistani prescriptions.
- **Dashboard Prescriptions screen:** upload with a 30 s busy message, then a review screen. Safety by design: the form is filled only from what was READ (the catalog suggestion is a separate line and "Use suggestion" copies it only when pressed), times and dose are prefilled only from an explicit pattern like "1+0+1" and labelled "please check", the caregiver must choose the patient and tick "I checked this medicine", and every add is a deliberate click. Add is two calls to two services (Care, then the status in Prescription): there is no transaction across them. So the screen lists Care's medicines again right before every add and blocks the same name with the same times; a failed add with an unclear outcome (no answer, 5xx) is checked against Care's list instead of being trusted; if only the second call fails, Retry calls only the second one, never Care twice. A duplicate would need a very unlikely race (two browsers at the same moment). The screen hides itself when the Prescription address is not configured. Tested with a mocked api only, no browser test yet.

- **Catalog matching, the RAG part (P4):** after the reader, each name + strength is searched in the catalog two ways, top 5 by embedding distance (`<=>`, only rows of the same embedding model) and top 5 by `pg_trgm` similarity; one embedding call per prescription. Then one Gemini call may choose **only among those candidates** (short keys c1, c2; a key of another item is rejected), or a spelling-only `ScoreMatcher` chooses (no key, fake reader, or Gemini failed). Safety rules live in `Domain/`: the read text is never changed, a different strength (`strengthMismatch`), no strength when several exist (`strengthUnverified`), a different dosage form (`formMismatch`) or an unlike name caps confidence at 0.5; flagged or under 0.7 is `lowConfidence`; matching has a 30 s budget of its own, a matching failure never fails the upload. Why RAG at all: a vision model alone invents or misreads brand names; the catalog constrains it.
- **Evaluation, say it exactly:** 22 made-up misspellings, fake embeddings and the spelling matcher: 22/22 brands (brand only; only 2 of the 22 score 0.7 or more). 10 unknown lookalike names: none shown confidently. This proves the pipeline, **not** real accuracy (easy synthetic set, no handwriting, Gemini not measured).

Answers to expect:
- *Why pgvector inside Postgres, not a vector database?* ~200 rows; one fewer system; transactions and backups for free.
- *Why Gemini?* One provider for vision, embeddings and later audio; free tier; behind `Microsoft.Extensions.AI` interfaces so it is replaceable. Risks: handwriting accuracy unproven, vendor dependence, **prescription photos are health data sent to Google: check data terms before real photos**.
- *How do you test AI code?* Fakes and stub HTTP handlers; no real calls in CI; one manual check with a synthetic image.
- *What stops prompt injection from text inside an image?* The model has no tools and no actions; its output is parsed as data, strictly validated and clamped; a human confirms every item.

## 9. Testing (know your numbers)

- Counts (last verified 30 Dec 2026): Reminder 559, Care 462, Prescription 291, dashboard 117 (Vitest), plus one Playwright click-through. Every test has an ID in `docs/testing/test-plan.md` (CA-, RM-, WEB-, PX-). The test report maps **safety rules to test IDs**.
- Layers: pure unit tests on `Domain/`; API tests with `WebApplicationFactory`; **integration tests with Testcontainers** (real PostgreSQL, the pgvector image for Prescription); Vitest + Testing Library; Playwright in a real browser against the whole stack.
- Techniques: a fixed `TimeProvider` (no real clock), fake WhatsApp/Gemini, tests that prove "the database decides" with parallel calls (two claims, one winner).
- **Honest points:** a few tests were flaky once (Docker connection) and are documented; the e2e step for patient edit was written but first run later, and it found the CORS bug; CI does not run e2e.

## 10. Security and privacy (a strong section)

Signature check on the webhook; JWT, lockout, ownership by `sub`, 404 for foreign rows; no secrets in code (user-secrets locally, environment in production); only placeholder phone numbers in the repo; logs hold ids, counts and error types, **never phone numbers, names, medicine names or message text**; API key sent only in a header, trimmed so a stray newline cannot leak it into an exception; image endpoint owner-only with `no-store`; planned rate limiting and retention (`docs/hardening-plan.md`), including deleting stored patient message text after 30 days.

## 10b. How the project was built (say this honestly)

Built in more than 30 small pull requests, one task per branch. For each task: a plan first, then a **developer agent** implements, a **reviewer agent** checks, then the full test suite, a secret scan, and **I (Fatima) review and merge**. The agents are Claude Code sub-agents defined in `.claude/agents/`; the rules are in `CLAUDE.md`. In an interview: you can explain every line because you reviewed every change, and you can describe the process as **AI-assisted with human architecture, review and decisions**. Do not claim you typed it all by hand; interviewers respect a clear, honest process. Real examples where review caught problems: the welcome message delaying reminders, the stale Missed alert after restore, stale embeddings when the generator changed, an API key that could leak through an exception.

## 11. Question bank (practise answering out loud)

1. **Why microservices for a small app?** Independent failure (AI must not stop reminders), different change rates, and to learn distributed patterns; the cost is real, so I kept three services, feature folders and no extra layers (ADR 001).
2. **What is the outbox pattern and why?** Save the event in the same transaction as the change; a background job publishes it. Avoids the dual-write problem (database saved, Kafka down).
3. **What if the consumer gets the same event twice?** It records event ids in `processed_events` and skips repeats; unique indexes protect the rest.
4. **What if events arrive out of order?** Snapshots plus `OccurredAt`: an older snapshot never overwrites a newer one. Per-patient key keeps order within a partition.
5. **How do you prevent two reminders for one dose?** A unique index on (patient, scheduled time) and `INSERT ... ON CONFLICT DO NOTHING`; the scheduler tick also runs only while a Redis lock is held (fail-open, so a rare duplicate message is possible; the index guarantees one dose row).
6. **Reply and Missed timer race?** Guarded `UPDATE ... WHERE status='Pending'`; exactly one wins.
7. **How do you handle time zones?** UTC in the database, local wall-clock times with IANA zone ids, conversion in a pure tested class, display in Asia/Karachi.
8. **Why is "No record" not "Missed"?** Because a lost event or an outage must never look like the patient skipped a dose.
9. **How does the webhook stay safe and fast?** Signature check, store and answer 200 quickly, duplicates ignored, text treated as data.
10. **How do you keep AI out of the safety path?** Reminders, replies and doses are plain code. AI only in the Prescription service, behind interfaces, with human confirmation.
11. **What did you do about prompt injection / hallucination?** No tools for the model, strict output validation and clamping, candidates-only selection, unreadable fields stay empty, caregiver confirms.
12. **How do you test without Meta or Gemini?** Fakes and stub handlers; one manual real run per provider.
13. **What would break with two instances?** The scheduler (double sends) and the outbox publishers (double publish). Fixed with a Redis lock (ADR 003) and `FOR UPDATE SKIP LOCKED`; still per process: the rate limiter counters.
14. **Rate limiting?** Built in Care (CA-148 to CA-160) with the built-in ASP.NET limiter, per IP for login and per caregiver for writes; the client IP behind a load balancer needs forwarded headers or everyone shares a bucket.
15. **How do you handle secrets?** User-secrets locally, environment variables in production; a start-up check refuses weak keys.
16. **What was the hardest bug?** Pick one: the stale Missed alert after restore (found by review), the CORS PUT bug (only a browser test sees it), the `\r` in copied secrets (`FormatException`), a Docker volume left in a bad state.
17. **What would you do next?** per-medicine adherence statistics (the 7-day view exists), a Playwright test for the Prescriptions screen, and measuring Gemini on real prescriptions.
18. **What are the limits?** Section 12.

## 12. Honest limits (say them before they are asked)

7-day adherence (`GET /patients/{id}/adherence`, "Last 7 days" on the patient page): percentage = Taken / (Taken + Missed) only over doses with a recorded answer, rounded DOWN, and only shown with at least 3 answered doses (1 of 1 must not say 100%); "No record" is shown separately and never counted as missed, because it also covers unwell replies, opted-out patients and lost events. History follows the CURRENT medicines, schedule and time zone: a deleted or changed medicine, or a changed time zone, rewrites past days (the outcomes stay in `dose_status` but no longer match a dose, so they show as "No record"); a backdated start date makes the earlier days "No record". Two queries, no N+1; the calculation is a pure class (`AdherenceCalculator`) that reuses `DayPlan` and `TodayStatus`.

A failed reply handler is retried at-least-once (the fixed answer can be sent twice; after 5 tries it stays unhandled); a duplicate reminder is possible if the Redis lock expires or Redis is down (fail-open on purpose); rate limiting only in Care and in memory (one Care instance); Prescription has no cleanup job (Care and Reminder do), and the Kafka retention rule for `processed_events` assumes the configured number; a reply after Missed is not linked to that dose; a dose whose first reminder never went out stays Pending; Care alert retry gives up after 5 attempts; voice notes are stored and ignored; no gateway; the Prescriptions screen is only unit-tested, with no browser test (matching is built, its real accuracy is unmeasured); the catalog is not medically reviewed; Gemini accuracy on real handwriting is untested; real Meta was verified by one manual run; deployment is done by the owner. Naming these shows judgement. The caregiver is not told when a patient opts out (no Care-side flag yet), and a bare "band" is deliberately not a STOP word.

## 13. Where to look in the code (open these before the interview)

| Topic | Path |
|---|---|
| Scheduler | `src/DawaiSehat.Reminder/Features/SendReminders/ReminderScheduler.cs`, `DoseEventStore.cs` |
| Due-dose rules | `src/DawaiSehat.Reminder/Domain/DueDoseCalculator.cs` |
| Reply parser and handler | `Domain/ReplyParser.cs`, `Features/HandleReplies/ReplyHandler.cs`, `ReplyTexts.cs` |
| Outbox (both services) | `Data/Outbox/OutboxWriter.cs`, `OutboxPublisher.cs` |
| Event sync | `Reminder/Features/SyncSchedules/ScheduleEventHandler.cs` |
| Alerts and Today | `Care/Features/Alerts/`, `Care/Features/Today/`, `Care/Domain/DayPlan.cs` |
| Patient edit/archive | `Care/Features/Patients/PatientEndpoints.cs`, `PatientLock.cs` |
| Auth | `Care/` Identity + JWT setup, `CorsSetup.cs` |
| Prescription catalog/embeddings | `Prescription/Features/Catalog/`, `Features/Embeddings/`, `Domain/CatalogCsv.cs` |
| Contracts | `src/DawaiSehat.Contracts/` |
| Dashboard | `web/src/api.ts`, `web/src/components/` |
| Decisions | `docs/decisions/001-*.md`, `002-*.md`, `docs/hardening-plan.md` |
| Tests | `tests/*`, `docs/testing/test-plan.md`, `test-report.md` |

## 14. Glossary (one line each)

- **Outbox:** table of events written in the same transaction as the change.
- **At-least-once / idempotent:** an event may arrive more than once; handling it twice has the same effect as once.
- **Consumer group:** Kafka members that share a topic's partitions; each message goes to one member.
- **Guarded UPDATE:** an update with a condition, so only one of two racing writers succeeds.
- **Row lock (`FOR UPDATE`):** blocks other writers of the same row until commit.
- **Redis lock:** a key with a random token and an expiry (`SET NX PX`) so only one instance runs a job; released only by its owner. **Fail-open:** if Redis is down, run anyway. **`SKIP LOCKED`:** a query skips rows another transaction holds.
- **JWT `sub`:** the subject claim; here the caregiver id.
- **CORS preflight:** the browser's `OPTIONS` question "may this origin send this method?".
- **RAG:** retrieve trusted rows first, then let the model answer only from them.
- **Embedding:** a list of numbers for a text; similar texts are close. `<=>` is pgvector's cosine distance.
- **pg_trgm:** spelling-tolerant search by three-letter pieces.
- **Testcontainers:** starts a real database in Docker for a test.
- **Design tokens:** colours and spacing kept as CSS variables in one place.
