# Dawai Sehat

WhatsApp medicine reminder agent for elderly patients in Pakistan. It sends dose reminders in Urdu (Roman Urdu), understands replies like "le li", and alerts a caregiver when a dose is missed.

This is a portfolio project. The owner (Fatima) reviews every change as architect and reviewer, and must be able to explain all code in interviews. Optimise for clarity and learning, not cleverness.

**The full product plan is in `docs/architecture.md`** (in English): features and phases, tech stack and why, the three services, Kafka topics, outbox, Redis, database tables and indexes, RAG, agent tools, safety rules and the 2-week build plan. Test cases are in `docs/testing/test-plan.md`. Read it before planning any feature, and follow its safety rules strictly.

Done so far: the reminder loop end to end (Care service with Identity/JWT, patients, medicines and caregiver alerts; Reminder service with scheduler, webhook, reply parsing, second reminder and Missed; Kafka with an outbox in both services; React dashboard; Dockerfiles and health endpoints; Playwright end-to-end test). Not done yet: Prescription service (photo, Gemini, RAG), Gateway (YARP), Redis lock, voice, rate limiting. Deployment is done by Fatima, not by Claude. Follow the build plan in section 12 of `docs/architecture.md`, one small task per pull request. The main branch is `master`.

## Current state

- Solution layout follows `docs/architecture.md` section 4.4: `src/` (AppHost, ServiceDefaults, Contracts, Reminder, Care) and `tests/` (Reminder.Tests, Care.Tests)
- `DawaiSehat.Reminder` (the former `DawaiSehat.Api`): ASP.NET Core minimal API on .NET 10
- `DawaiSehat.AppHost` (.NET Aspire) starts PostgreSQL (Docker, data volume) with databases `reminder_db` and `care_db`, Kafka and the Reminder and Care services; Prescription and Redis are added by the tasks that need them
- `DawaiSehat.Reminder/Data/`: `ReminderDbContext`, EF Core migrations (tool pinned in `dotnet-tools.json`); connection string `ConnectionStrings:reminder-db` (Aspire sets it; without Aspire use `dotnet user-secrets`)
- `IWhatsappSender` with `FakeWhatsappSender` and `MetaWhatsappSender` (typed HttpClient, `IOptions<WhatsappOptions>`)
- `POST /send-message`: sends a reminder through the Meta WhatsApp Cloud API
- Template send: `IWhatsappSender.SendTemplateAsync` with `WhatsappTemplates` (4 approved templates, names and language from config); `POST /send-template/dose-reminder` is for manual testing only
- `GET /webhook`: Meta verification (hub.mode, hub.verify_token, hub.challenge)
- `POST /webhook`: checks the Meta signature (`WhatsApp:AppSecret`), reads text and voice messages (`Features/ReceiveReplies/`), saves them in PostgreSQL table `inbound_messages` (unique `whatsapp_message_id`, `INSERT ... ON CONFLICT DO NOTHING`), answers 200; logs counts only, never numbers or text. With `UseFake=false` the app refuses to start if a Meta setting is missing
- `Domain/ReplyParser`: rule-based reading of replies (Roman Urdu and Urdu script) into `ReplyIntent` (Taken, Later, NotTaken, Unwell, Unknown); connected to the webhook through `Features/HandleReplies/ReplyHandler`: a reply updates the newest Pending dose of the last 2 hours (Taken / Unwell change the status, Later / NotTaken only store the intent), the patient gets a fixed Roman Urdu answer (all texts in `ReplyTexts.cs`, to be reviewed by Fatima), and the message `STOP` sets `patients.opted_out_at` so the scheduler skips the patient. Not built yet: caregiver alerts in Care (Care does not consume the `doses` events), voice
- Welcome message (Reminder, `ReminderScheduler.WelcomePatientAsync`): the first tick after a patient reaches Reminder sends the approved template `welcome_consent` (patient name) once, AFTER all dose work of the tick and for at most 5 patients per tick (Meta client timeout 10 s); columns `patients.welcomed_at` and `welcome_attempts` (migration `AddWelcome` marks all existing patients as welcomed); the attempt is claimed with a guarded UPDATE, at most 5 attempts, a failure is logged (id and error type) and never blocks or delays reminders; a blank name ends the welcome for good; Care events never overwrite these columns; opted-out and inactive patients are skipped; no restart path after STOP yet
- Follow-up of unanswered doses (Reminder): 30 minutes after the first reminder one second reminder (`reminders_sent` = 2), 30 minutes later the dose becomes `Missed` and a `DoseMissed` row is written to the Reminder `outbox_messages` in the same transaction (timers `Reminder:SecondReminderAfterMinutes`, `Reminder:MissedAfterSecondMinutes`, default 30, minimum 1; opted-out or inactive patients are never escalated). An unwell reply also writes a `PatientUnwell` outbox row (best effort, after the fixed safety message). A Taken reply that really changes the dose (Pending to Taken) also writes a `DoseTaken` outbox row in the same transaction; the transaction is tried twice; if both fail, the dose is still marked Taken (without the event) and the patient is still thanked, also when a commit succeeded but an error followed. `OutboxPublisher` sends both to Kafka topic `doses` (key = patient id; off without `ConnectionStrings:kafka`). Care consumes them (caregiver alerts, see the Care line below)
- `DawaiSehat.Care`: ASP.NET Core Identity (`Caregiver` in table `caregivers`, own database `care_db`) with JWT access tokens: `POST /auth/signup`, `POST /auth/login`, `GET /me`; lockout after 5 failures; `Jwt:SigningKey` (secret, min 32 chars) is validated at start; patients (`POST /patients`, `GET /patients`, `GET /patients/{id}`, table `patients`): the caregiver id comes only from the JWT `sub` claim, another caregiver's patient is 404, the WhatsApp number is unique across all patients (409, also under a race); medicines (`POST/GET /patients/{id}/medications`, `DELETE .../{medId}`, tables `medications` and `medication_schedules`): ownership is checked through the patient, instructions are a fixed set, times are local wall-clock `HH:mm` in the patient's time zone (UTC conversion is the Reminder service's job), max 30 per patient; outbox: patient and medicine changes write an `outbox_messages` row in the same transaction (events `PatientRegistered`, `MedicationScheduleChanged` in `DawaiSehat.Contracts`, topics `care.patients` and `care.medications`, key = patient id); `OutboxPublisher` sends them to Kafka (`ConnectionStrings:kafka`, off when missing); Reminder reads them (`Features/SyncSchedules/`, consumer group `reminder`, manual commit after the DB transaction) into its own tables `patients`, `patient_schedules` (one row per medicine time, local `time`), `schedule_versions` and `processed_events`: duplicate events are skipped, an older snapshot never overwrites a newer one, unreadable messages are skipped (off with a warning when `ConnectionStrings:kafka` is missing); `ReminderScheduler` (`Features/SendReminders/`, a background job, tick every 30 s, `Reminder:TickSeconds`) asks `Domain/DueDoseCalculator` which doses are due (local time to UTC with `TimeZoneInfo`, weekdays, start/end date, grace window 10 minutes, no late catch-up, several medicines at one time = one dose), inserts one `dose_events` row per patient and time (unique index, `INSERT ... ON CONFLICT DO NOTHING`) and sends the `dose_reminder` template; failed sends are retried inside the grace window; inactive and opted-out (`patients.opted_out_at`) patients are skipped; one failing patient never blocks the others; single instance only (no Redis lock yet)
- Caregiver alerts (Care, `Features/Alerts/`): a background consumer (group `care`, topic `doses`, off without `ConnectionStrings:kafka`, manual commit, permanent data errors SQLSTATE 22/23 skipped) handles `DoseMissed` and `PatientUnwell` (event name from the Kafka header `event-type`). In one transaction it records the event id in `processed_events` and saves a `caregiver_alerts` row (unique `source_event_id`; unknown patient, duplicate and unreadable messages are skipped); only then it sends the WhatsApp template `caregiver_missed_dose` / `caregiver_unwell_alert` to the caregiver through Care's own small sender (`Care/Messaging/`, Fake or Meta by `WhatsApp:UseFake`, start-up check of `WhatsApp:Token` and `WhatsApp:PhoneNumberId`; copied from Reminder on purpose). `whatsapp_sent_at` is set only on success; the first send is attempt 1 (`whatsapp_attempts`), a failed send is logged (ids and error type) and `AlertRetryService` (every `Alerts:RetrySeconds`, default 30, needs the database) sends again: at most 5 attempts, only alerts younger than 24 hours, each attempt claimed in the database first (overlap-safe, one Care instance planned); an empty caregiver number is never sent to; the Meta call times out after 10 s; a stale WhatsApp token is not detected at start (it shows as `whatsapp_sent_at` null); a `PatientUnwell` for an unknown patient is logged as Error. The same consumer handles `DoseTaken` and keeps table `dose_status` (patient id + scheduled UTC time, Taken or Missed; Taken beats Missed in either arrival order; written in the same transaction as `processed_events`; an unknown event type is skipped as unreadable). `GET /today` (own active patients only) merges today's doses (from the medicine schedules, patient's time zone, `Domain/DayPlan`, copy of Reminder's rules) with `dose_status`: Taken / Missed from the table, otherwise Upcoming (future), Waiting (up to 75 minutes after the dose time) or NoRecord (neutral, NOT Missed: unwell reply, opted-out patient, medicine added after its time, Reminder down or a lost event all end here; Care alerts stay the source for Unwell and Missed; deleting or changing a medicine removes its dose from the screen). For DoseMissed the status row is written after the alert commit, best effort, so it can never block an alert. API: `GET /alerts` (own patients only, newest first, `take` 50 default and 100 max, `unseenOnly`) and `POST /alerts/{id}/seen` (idempotent; foreign or missing = 404).
- Dashboard (`web/`, Vite + React + TypeScript, plain CSS, Vitest + Testing Library, no router library): login/signup, "Today" (default screen: each active patient's doses of today with the status Taken, Missed, Waiting, Upcoming or "No record" as text and colour, refresh every 15 s), patients (list, add), patient detail (medicines list, add, delete) and alerts (newest first, unseen filter, mark seen, refresh every 15 s, times shown in Asia/Karachi, WhatsApp sent or not). One API client `src/api.ts` (address from `VITE_CARE_API_URL`, build-time; token in memory and `sessionStorage` only; 401 with a token returns to login). All text is rendered as plain text. Care allows the dashboard through CORS: setting `Cors:AllowedOrigins` (list, default empty = no CORS; `*` refused; Development allows `http://localhost:5173`; GET, POST, DELETE, headers Authorization and Content-Type, no credentials). Navigation: Today | Patients | Alerts | Log out. Not built yet: 7-day adherence, prescription screen, gateway
- Local testing uses a Visual Studio Dev Tunnel and `src/DawaiSehat.Reminder/DawaiSehat.Reminder.http`
- Run and demo locally: `docs/run-locally.md` (AppHost, fake WhatsApp, short demo timers, simulating a reply with `web/e2e/send-reply.mjs`, troubleshooting); Playwright click-through test `npm run e2e` and the recorded demo `npm run e2e:demo` in `web/e2e/` (needs the stack running, not part of `npm test` or CI); video script in `docs/demo-script.md`
- `Dockerfile` in `src/DawaiSehat.Care` and `src/DawaiSehat.Reminder` (multi-stage, .NET 10, non-root, port 8080, tzdata; build from the repo root). Health probes work in every environment: `/health/live` (no dependencies) and `/health/ready` (database connection, no details); `/health` and `/alive` stay Development only. `--migrate` works inside the image (command in `docs/deployment-handoff.md`)
- `README.md` (repo root): what the project is, what works today, Mermaid architecture diagram, design decisions, quick start, honest known limits, docs index. Keep it true: update it when a feature is added or a limit is removed
- `docs/testing/test-report.md`: readable test report built from the test plan (scope, environment, results by area, safety rules mapped to test IDs, flaky tests, what is not tested, defects found and fixed). Update the counts when tests are added

## Target architecture (build towards this step by step)

Three microservices in one repository, each its own ASP.NET Core project with its own PostgreSQL database (details in `docs/architecture.md`):

- `DawaiSehat.Care`: caregivers, patients, medications, schedules, JWT login
- `DawaiSehat.Prescription`: prescription photo extraction with Gemini + RAG (pgvector medicine catalog)
- `DawaiSehat.Reminder`: scheduler, WhatsApp send, webhook, reply parsing, missed-dose alerts (formerly `DawaiSehat.Api`)
- Plus: `DawaiSehat.Gateway` (YARP), `DawaiSehat.Contracts` (event records only), `DawaiSehat.AppHost` (.NET Aspire), `DawaiSehat.ServiceDefaults`, React dashboard in `web/`

Keep it simple:
- One project per service with feature folders and a `Domain/` folder; one test project per service. No four-project Clean Architecture inside a service.
- Services talk through Kafka events with an outbox; never read another service's database.
- No new service without an ADR in `docs/decisions/`.

Do not jump ahead. Add a technology only when the current task needs it.

## Rules

- Never put secrets (tokens, verify token, connection strings with passwords) in code, appsettings, `.http` files or commits. Use `dotnet user-secrets` locally.
- Never commit real phone numbers. Use `92XXXXXXXXXX` placeholders.
- Keep `WhatsApp:UseFake` working so the app runs without Meta.
- Every new behaviour gets tests (unit, API or integration as fits). Run `dotnet build` and `dotnet test` before saying a task is done.
- Every pull request adds or updates its test cases in `docs/testing/test-plan.md` (ID, scenario, expected result, status, test name). Use fakes for WhatsApp and Gemini in tests; never call real external services in CI.
- Do not deploy, create cloud resources, or change AWS settings. Deployment is done by Fatima. Instead, keep `docs/deployment-handoff.md` current: Dockerfile, health endpoint, environment variable and secret names (never values), migrations, Kafka topics, Redis use.
- Deadline: a working application by 8 Dec 2026 (the reminder loop plus a minimal dashboard; Prescription RAG and Extended features come after; extended from 6 Dec on 4 Dec). Core features come before Extended ones (see section 2 and 12 of `docs/architecture.md`). Never merge half-finished features.
- Respond to Meta webhooks with 200 quickly; handle duplicate deliveries idempotently.
- Store times as UTC (`timestamptz`); show them in Asia/Karachi.

## Workflow

1. Start every feature in plan mode. Write the plan, list files to change, and wait for approval.
2. One task = one branch = one small pull request. Branch names: `feature/<short-name>`, `fix/<short-name>`.
3. Use the `developer` agent to implement and the `reviewer` agent to check before opening the PR.
4. Pull request description must include:
   - What changed and why
   - Architecture decisions and trade-offs
   - New concepts used, explained simply (Fatima is learning; she reviews in Roman Urdu/English)
   - How to test manually (`.http` requests)
5. Never merge, never push to `master`, never deploy. Fatima merges after review and deploys.

## Commands

- Build: `dotnet build`
- Test: `dotnet test` (integration tests start PostgreSQL in Docker; Docker Desktop must be running). Only fast tests: `dotnet test --filter "Category!=Integration"`
- New migration: `dotnet dotnet-ef migrations add <Name> --project src/DawaiSehat.Reminder --output-dir Data/Migrations`
- Run everything (Aspire): `dotnet run --project src/DawaiSehat.AppHost`
- Run Reminder only: `dotnet run --project src/DawaiSehat.Reminder`
