# Dawai Sehat

[![CI](https://github.com/SyedaFatimaAsim/dawai-sehat/actions/workflows/ci.yml/badge.svg)](https://github.com/SyedaFatimaAsim/dawai-sehat/actions/workflows/ci.yml)

A WhatsApp medicine reminder for elderly patients in Pakistan. It sends dose reminders in Roman Urdu, understands replies like "le li", and alerts a family caregiver when a dose is missed.

**This is not a medical device and gives no medical advice.** It only follows the schedule a caregiver entered.

This is a portfolio project. It is built in small pull requests, and every change is reviewed.

## The problem

Older people in Pakistan use WhatsApp far more than apps. Many medicine reminder apps need a download, and the family is often in another city or country. They do not know if a dose was missed.

Dawai Sehat works like this:

- The **patient** installs nothing. She gets a WhatsApp message and answers in plain Roman Urdu.
- The **caregiver** (son or daughter) uses a small web dashboard to add and edit the patient (or archive it) and add medicines, and sees today's status and alerts.
- If the patient does not answer, she is reminded once more. If there is still no answer, the caregiver gets a WhatsApp message and a dashboard alert.
- If the patient writes that she feels unwell, she gets a fixed safety message at once (no advice, "call 1122 in an emergency") and the caregiver is alerted.

## What works today

The reminder loop works end to end, tested with a fake WhatsApp sender:

1. A caregiver signs up, logs in, adds a patient and medicines with daily times (dashboard).
2. At the dose time the Reminder service sends the approved WhatsApp template `dose_reminder`.
3. The patient replies. The rule-based parser understands Roman Urdu and Urdu script ("le li", "baad mein", "nahi li", "seene mein dard"). The dose becomes Taken, or stays Pending. The patient gets a short fixed answer.
4. No answer: after 30 minutes one second reminder. After 30 more minutes the dose becomes Missed.
5. The Missed dose reaches the caregiver as a WhatsApp template message and as an alert on the dashboard. The caregiver can mark it seen.
6. Today's screen shows each dose with a status word: Taken, Missed, Waiting, Upcoming or "No record".
7. `STOP` (also `band karo`, `band karein`, `band kar do` and the Urdu words; a bare "band" is NOT a STOP word) opts the patient out. The scheduler skips her from then on. Only her own `START` (or `shuru`, `dobara shuru`, `shuru karo`, `شروع`) turns reminders back on.
8. An unwell reply always gets the fixed safety message, even if the patient is opted out or has no open dose.

Separately, the **Prescriptions** screen lets the caregiver upload a photo of a prescription, check each medicine that was read against the photo, and add it to a patient or reject it, then confirm the prescription. Nothing is added automatically and the screen is unit-tested only (no browser test yet).

A Playwright test clicks through the whole flow in a real browser (see the test report).

## Architecture

```mermaid
flowchart LR
    CG[Caregiver] --> WEB[Dashboard<br/>React]
    WEB -->|HTTPS + JWT| CARE[Care service]
    CARE --- CDB[(care_db)]
    REM[Reminder service] --- RDB[(reminder_db)]

    CARE -->|outbox| K1{{Kafka<br/>care.patients<br/>care.medications}}
    K1 --> REM
    REM -->|outbox| K2{{Kafka<br/>doses}}
    K2 --> CARE

    PAT[Patient on WhatsApp] <-->|templates and replies| META[Meta WhatsApp<br/>Cloud API]
    META -->|signed webhook| REM
    REM -->|reminders| META
    CARE -->|caregiver alerts| META
```

- **Care** owns caregivers, patients, medicines, alerts and the "today" view. Login uses ASP.NET Core Identity and JWT.
- **Reminder** owns the schedule copy, the scheduler, the webhook, reply parsing, follow-up and Missed.
- The services never read each other's database. They talk through Kafka events. Each service writes its events to an **outbox** table in the same database transaction as the change, and a background job publishes them.
- Topics: `care.patients` (`PatientRegistered`) and `care.medications` (`MedicationScheduleChanged`) from Care to Reminder. `doses` (`DoseTaken`, `DoseMissed`, `PatientUnwell`) from Reminder to Care.
- The dashboard talks to Care only.
- **Prescription** (not in the diagram; the dashboard calls it directly, like Care): own database `prescription_db` with the `vector` and `pg_trgm` extensions, checking of Care's login token, health endpoints, and **photo upload with reading**: `POST /prescriptions` takes a JPEG or PNG (up to 5 MB, content type and first bytes checked, 20 uploads per caregiver per UTC day, counted in a table so deleting does not give a place back), a reader returns the medicine lines (name, strength, dose, times per day, duration, before/after food) as a draft list, and `GET`, `GET /image` and `DELETE` work for the owner only. The reader is a fake (`PrescriptionReader:UseFake`, development only) or the Gemini vision model (`Gemini:ApiKey`); **the Gemini reader was tested only against a fake HTTP handler plus one manual call, not in CI against the real service**. Without a key an upload answers 503. **Each item is then matched to the medicine catalog (RAG):** candidates are retrieved by vector and spelling search, and Gemini (or, without a key or with the fake reader, a spelling-only matcher) picks one of them or none. The match is only a suggestion with a confidence; the read text is never changed, and a different strength, a missing strength when several exist, or a different dosage form is flagged. Accuracy on real prescriptions is unmeasured. **The confirm step records what the caregiver decided for each item (`POST /prescriptions/{id}/items/{itemId}/status` with Added, Rejected or Pending, then `POST /prescriptions/{id}/confirm`); it never edits what was read and creates no medicine: the dashboard is meant to add each medicine to Care itself. The dashboard "Prescriptions" screen is built (upload, the photo next to the items, a form per medicine filled only from what was read, the catalog suggestion on a separate line with warnings, "I checked this medicine", add to Care, reject, confirm); it hides itself when `VITE_PRESCRIPTION_API_URL` is not set.** A starter catalog of 194 medicines (`medicines.csv`, drafted by Claude from general knowledge, NOT medically reviewed) can be loaded with `--seed-catalog`; embeddings need a Gemini key. It does not use Kafka.

Full design and the reasons: [docs/architecture.md](docs/architecture.md) and [ADR 001](docs/decisions/001-microservices.md).

## Key design decisions

| Decision | Why |
|---|---|
| Outbox in both services, at-least-once delivery, idempotent consumers | A change and its event are saved together, so an event is never lost when Kafka is down. Duplicates are possible, so every consumer records event ids in `processed_events` and skips repeats |
| One database per service, no cross-service reads | Services can fail and change separately. Reminder keeps its own copy of the schedules, so reminders do not depend on Care being up |
| Snapshot events (`MedicationScheduleChanged` holds all current medicines) | A late or repeated event cannot leave Reminder with half a schedule. An older snapshot never overwrites a newer one |
| Guarded `UPDATE ... WHERE status = 'Pending'` | When a reply and the Missed timer race, exactly one wins, in the database, without locks in code |
| Unique indexes decide duplicates (dose per patient and time, WhatsApp message id, alert per event) | The database is the single judge, also under parallel requests |
| Safety messages do not depend on the dashboard or the outbox | The unwell message is sent first. A failing outbox or status write is logged but never blocks it |
| Fake WhatsApp sender (`WhatsApp:UseFake`) | The app runs without Meta, and tests and CI never call real services |
| Times stored as UTC (`timestamptz`), shown in Asia/Karachi | Medicine times are local wall-clock times in the patient's time zone and converted with IANA zones |
| Reply parser is rules, not AI | Predictable and testable. If unsure, it asks a plain yes/no question. Unwell wins over every other meaning |

## Tech stack

- C# on .NET 10, ASP.NET Core minimal APIs, EF Core with PostgreSQL (Npgsql)
- Kafka (Confluent.Kafka), transactional outbox
- ASP.NET Core Identity and JWT
- Redis (StackExchange.Redis): scheduler lock only, [ADR 003](docs/decisions/003-redis-scheduler-lock.md)
- .NET Aspire (starts PostgreSQL, Kafka, Redis and the services with one command)
- Meta WhatsApp Business Cloud API (approved templates)
- React, TypeScript and Vite for the dashboard
- Tests: xUnit, FluentAssertions, Testcontainers, WebApplicationFactory, Vitest, Playwright
- GitHub Actions for CI, Docker for the service images

## Repository layout

```
src/
  DawaiSehat.Care/            caregivers, patients, medicines, alerts, today view
  DawaiSehat.Reminder/        scheduler, webhook, reply parsing, follow-up, outbox
  DawaiSehat.Prescription/    upload and photo reading (fake or Gemini), medicine catalog CSV, seed command, embedding generators, catalog matching (RAG), confirm step
  DawaiSehat.Contracts/       event records and topic names only
  DawaiSehat.ServiceDefaults/ shared setup (health, telemetry)
  DawaiSehat.AppHost/         .NET Aspire: local run of everything
tests/
  DawaiSehat.Care.Tests/
  DawaiSehat.Reminder.Tests/
  DawaiSehat.Prescription.Tests/
web/                          React dashboard, Vitest tests, Playwright e2e
docs/                         architecture, guides, test plan and report
```

Each service is one project with feature folders and a `Domain/` folder, plus one test project.

## Quick start

You need the .NET 10 SDK, Docker Desktop (running), Node 24 and git. No Meta account is needed: WhatsApp is faked.

Short version (the full steps, timers for a demo and troubleshooting are in [docs/run-locally.md](docs/run-locally.md)):

```
dotnet tool restore
dotnet user-secrets set "Jwt:SigningKey" "<random text, at least 32 characters>" --project src/DawaiSehat.Care
dotnet user-secrets set "Jwt:SigningKey" "<same value as Care>" --project src/DawaiSehat.Prescription
dotnet run --project src/DawaiSehat.AppHost --launch-profile http
```

In a second terminal: `cd web`, `npm ci`, `npm run dev`, then open http://localhost:5173.

## Tests

- `dotnet test` runs all .NET tests. The integration tests start PostgreSQL in Docker, so Docker must be running. `dotnet test --filter "Category!=Integration"` runs only the fast ones.
- `npm test` in `web/` runs the dashboard tests.
- Results, how to run the end-to-end test, safety coverage and known gaps: [docs/testing/test-report.md](docs/testing/test-report.md).
- Last verified counts: Reminder 406 and Care 373 (15 Dec 2026), Prescription 291 (22 Dec 2026), dashboard 105 (22 Dec 2026). All passing.

## Demo video

A recorded click-through (about 8 to 10 minutes, no sound) is made by `npm run e2e:demo`. The file is not stored in git. Link: _to be added by the owner_. The scene list is in [docs/demo-script.md](docs/demo-script.md).

## Safety and privacy rules

- No medical advice, no diagnosis. An unwell reply gets a fixed text, not an AI answer.
- A caregiver sees only their own patients. Another caregiver's patient gives 404, the same as a missing one.
- Logs hold ids, counts and error types. They never hold phone numbers, names, medicine names or message text.
- No secrets in code, config files or commits. Locally they live in `dotnet user-secrets`, in production in environment variables.
- Only placeholder numbers like `92XXXXXXXXXX` appear in code, tests and docs.
- The webhook checks the Meta signature and fails closed if no app secret is set.
- Message text is data, never an instruction. The parser has no way to act on text.

## Known limits and next steps

Not built yet:

- **The rest of Prescription:** a real-browser test of the new screen (it is unit-tested only, no Playwright test yet). Photo upload, reading and catalog matching (RAG) exist; their accuracy on real prescriptions is unmeasured (see [ADR 002](docs/decisions/002-prescription-service.md)); the caregiver checks and adds every medicine through the dashboard screen, nothing is added by itself.
- **7-day adherence is a simple history, not a report.** `GET /patients/{id}/adherence` and the "Last 7 days" section show each day's doses and "Taken: X% (a of b answered doses)": Taken / (Taken + Missed) over doses with a recorded answer, rounded down, and only with at least 3 answered doses (otherwise "Not enough answers"). Doses with no record are shown separately and are never counted as missed. History follows the CURRENT medicines, schedule and time zone: a deleted or changed medicine, or a changed time zone, rewrites past days (the outcomes stay in `dose_status` but no longer match a dose, so they show as "No record"); a backdated start date makes the earlier days "No record". `dose_status` is kept 90 days (the view allows 14 days at most). No per-medicine statistics or charts.
- **Gateway (YARP).** The dashboard calls Care directly.
- **More than one instance.** The Reminder scheduler lock (Redis) and the outbox claim (`SKIP LOCKED`) make several Reminder and Care instances safe for reminders and events, but this was only tested with two schedulers or publishers in one test, not with real parallel deployments. Without `ConnectionStrings:redis` run ONE Reminder instance. If Redis is down the scheduler still runs (fail-open), so with several instances a reminder can be sent twice (the unique index only prevents a duplicate dose row, not a duplicate message). The rate-limit counters are still per process.
- **Reply retry is at-least-once, not exactly-once.** When the reply handler throws, the stored message is run again by a background sweeper (`ReplyRetryService`: up to 5 tries in 60 minutes, not before 2 minutes). If the handler already sent its WhatsApp answer and then something failed before the message was marked handled, the retry can send the fixed answer a second time. A Taken reply cannot change a dose twice; the STOP, START and unwell messages can be repeated (a repeated safety message is accepted, a missing one is worse). After 5 failed tries a message stays unhandled and a Warning is logged; there is no alert for that yet.
Effects of at-least-once and of the 10-minute reply rule:
- **Effective retry window:** `ReplyHandler` ignores a dose reply (Taken, Later, NotTaken) older than 10 minutes. A dose reply retried later than that is marked handled with no change and no answer. Only unwell replies are really retried for up to `ReplyRetry:MaxAgeMinutes` (60).
- **A retried unwell reply can write a second `PatientUnwell` outbox row** (new event id, Care does not remove such duplicates), so a caregiver may get two alerts.
- **Order:** a failed STOP retried after the patient's newer START can opt the patient out after the newer message. Accepted and documented.
- **Unknown sender:** a reply from a number Reminder does not know yet is marked handled and never retried.
- **Deploy order:** stop the old Reminder instances BEFORE running `--migrate` (or migrate and deploy back to back). Rows the old version stores after the backfill have `handled_at` empty and would be replayed when the new version starts (duplicate answers, repeated STOP, START and unwell messages).
- **Voice notes.** A voice message is stored and ignored.
- **Rate limiting in Prescription and Reminder.** Care has it (login 5 per minute and signup 3 per hour per address, writes 60 and reads 300 per minute per caregiver); the counters are in memory, so only one Care instance is supported, and behind a load balancer `ForwardedHeaders__KnownProxies` must be set (see `docs/deployment-handoff.md`). Prescription has its own daily upload cap only.
- **Patients are archived, not deleted.** A caregiver can edit name, language and time zone and archive or restore a patient, but cannot change the WhatsApp number or delete a patient for good. An archived patient keeps its number, so the number cannot be used for a new patient.
  - Restore does not reverse STOP: an opted-out patient stays opted out. An archived patient's number stays reserved and there is no way to release it yet.
  - Archive ordering relies on `OccurredAt` from one Care instance and clock (Reminder ignores an older event). Medicines can still be deleted for an archived patient.
  - A dose is never marked Missed when its last reminder is older than 2 hours, so a late restore cannot alert about an old dose. The same rule means a Reminder downtime longer than 2 hours loses that Missed alert.
- **STOP and START word lists.** Whole-message words only, to be reviewed by a native speaker. A bare "band" is deliberately NOT a STOP word, because it can mean "the medicine is finished"; the bare Urdu word for it is still on the list and Fatima decides. The caregiver is NOT told when a patient opts out (no Care-side flag yet; future work). Opt-in is only by the patient's own message; the dashboard cannot restart reminders. After START there is no catch-up for the stopped period.
- **Cleanup covers only Care and Reminder tables.** A retention job deletes old sent outbox rows, processed events, inbound messages, dose status and alerts (periods in `docs/hardening-plan.md`). Prescription has no cleanup yet (a `Draft` left by a crash stays until the caregiver deletes it). The job assumes Kafka keeps messages for 7 days or less (`Retention:ProcessedEventsDays` must stay longer than the topic retention).
- **Welcome and consent message** is sent once to each new patient (template `welcome_consent`, up to 5 attempts). A restart after STOP (START) never sends a second welcome; the STOP confirmation carries the START hint, because the approved welcome template cannot change.
- **Real Meta end to end.** The automated tests use the fake sender. One manual run with real Meta was done on 14 Dec 2026: the reminder, the missed-dose caregiver alert and the unwell caregiver alert all reached a real phone. Real webhooks coming from Meta, voice messages and a long-running deployment are not verified.
- Deployment is done by the owner. This repository provides Dockerfiles, health endpoints and [docs/deployment-handoff.md](docs/deployment-handoff.md).

Known accepted gaps in the follow-up logic (all listed in the hand-off notes): a reply after a dose became Missed is not linked to it; a dose whose first reminder never went out stays Pending; a crash between the unwell message and its outbox write loses that alert; a retried reply can repeat the fixed answer (see "Reply retry" above).

## Documentation

| Document | What it holds |
|---|---|
| [docs/architecture.md](docs/architecture.md) | Product plan, services, topics, data, safety rules, build plan |
| [docs/run-locally.md](docs/run-locally.md) | Run everything on one computer, simulate a reply, run the tests |
| [docs/demo-script.md](docs/demo-script.md) | Scenes of the demo video |
| [docs/deployment-handoff.md](docs/deployment-handoff.md) | Dockerfiles, health checks, settings and secret names, migrations, topics |
| [docs/hardening-plan.md](docs/hardening-plan.md) | Rate limiting and running more than one instance (built), data cleanup (built) |
| [docs/interview-guide.md](docs/interview-guide.md) | Study guide to explain the project in an interview: pitch, decisions with reasons, question bank, honest limits |
| [docs/testing/test-plan.md](docs/testing/test-plan.md) | Every test case with ID, status and test name |
| [docs/testing/test-report.md](docs/testing/test-report.md) | Results, safety coverage, flaky tests, gaps |
| [docs/decisions/001-microservices.md](docs/decisions/001-microservices.md) | Why three services |
| [docs/decisions/002-prescription-service.md](docs/decisions/002-prescription-service.md) | Prescription service: pgvector and pg_trgm, choices for the build |
| [docs/decisions/003-redis-scheduler-lock.md](docs/decisions/003-redis-scheduler-lock.md) | Why the scheduler lock is in Redis and fails open |
