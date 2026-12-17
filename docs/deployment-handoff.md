# Deployment hand-off

What Fatima needs to deploy each service. Claude keeps this file current and never deploys.
Secret and variable **names only, never values**. In .NET, `WhatsApp:Token` is set as the environment
variable `WhatsApp__Token` (double underscore). Locally use `dotnet user-secrets`.

Status: Reminder and Care services, each with a production Dockerfile and health probes; the Prescription service skeleton (own database, token check, health) has them too. Nothing is deployed by Claude.

## Reminder Service (`src/DawaiSehat.Reminder`)

| Item | Value |
|---|---|
| Dockerfile | `src/DawaiSehat.Reminder/Dockerfile`. Build from the repo root: `docker build -f src/DawaiSehat.Reminder/Dockerfile -t dawai-reminder .` See "Docker images" below |
| Health endpoint | `/health/live` (liveness, no dependency) and `/health/ready` (readiness, checks the `reminder_db` connection), always on. `/health` and `/alive` remain Development only. See "Docker images" below |
| Database | PostgreSQL database `reminder_db` (one server, one database per service). Table `inbound_messages` so far |
| Kafka | Reminder is a **consumer** (background `ScheduleSyncService`, `Confluent.Kafka`). Consumer group `reminder`; the client looks for new topics every 5 seconds (`topic.metadata.refresh.interval.ms`, default would be 5 minutes), so a topic that is created after the service started is picked up quickly; topics read: `care.patients` (`PatientRegistered`) and `care.medications` (`MedicationScheduleChanged`). Auto-commit is off: the offset is committed only after the database transaction succeeded. Start position for a new group: earliest. **Retried** (every 2 seconds, later messages on the partition wait): connection or timeout errors, i.e. the database is down. **Skipped and committed** (logged by topic/partition/offset only, never the content): bad JSON, bad time or weekday, missing fields, text longer than the column limits (`FieldLimits`) or containing a NUL character, and any PostgreSQL error with SQLSTATE class 22 (data exception) or 23 (constraint violation). Skipped messages are lost for good: a dead-letter topic to park them is a follow-up. Kafka client errors are logged by error code only. Without `ConnectionStrings__kafka` the reader is off and a warning is logged. Run one Reminder instance or several: the group splits partitions, and per-patient order is kept because the key is the patient id |
| Reminder scheduler (migration `AddDoseEvents`) | Background job `ReminderScheduler` (hosted service, runs in the same process; started only when `ConnectionStrings__reminder-db` is set). Every tick it creates one `dose_events` row per patient and time (unique index on `patient_id, scheduled_at`; partial index on `scheduled_at` where `status = 'Pending'`) and sends the `dose_reminder` template through the same sender as the webhook (`UseFake=true` logs only). Grace window 10 minutes (constant in code): a reminder is never sent later than that. New column `patients.opted_out_at` (set by the STOP reply in a later PR; Care events never change it). **`dose_events` holds medicine names**. Logs contain counts, patient ids and dose ids only. **Run exactly one Reminder instance for now**: with two, both could send the same reminder; the unique index keeps one dose row, not one message. A Redis lock (or `FOR UPDATE SKIP LOCKED`) is the follow-up before scaling out. **Known limitations:** (1) the dose row's `medicines` text is frozen when the row is created: a medicine added later for the same time gets no reminder for that dose if one was already sent (it is included from the next day). (2) Patients are handled one after the other, so a slow WhatsApp sender delays the patients behind it inside the 10 minute grace window. Run `--migrate` before deploying this version |
| Replies (migration `AddDoseReplyColumns`) | `POST /webhook` now acts on each NEWLY stored text message (`Features/HandleReplies`): updates the newest Pending dose of the last 2 hours (new nullable columns `dose_events.responded_at`, `dose_events.response_intent`) and answers with a fixed text through the normal sender (a free-text message, so it works inside Meta's 24 hour window opened by the patient's reply). The message `STOP` (whole message) sets `patients.opted_out_at` and the scheduler then skips the patient. An opted-out patient writing something else gets no answer, except the fixed safety message when the text reads as unwell. The webhook still answers 200 whatever happens in the handler (only the error type is logged). **No new settings or secrets.** Run `--migrate` before deploying this version. Limits: no caregiver alert yet (Care does not consume `doses` yet; the unwell text does not promise one), voice messages are not handled, the answer is sent inside the webhook request. **Safety rule: a text that reads as unwell ALWAYS gets the fixed safety message (even with no dose, an inactive or opted-out patient, or an old SentAt); marking the dose Unwell is best effort. STOP and unwell sends are retried once on failure. Meta's `SentAt` is used for the 2 hour window and `responded_at` (clamped to now if more than 1 minute ahead); a non-unwell reply older than 10 minutes is ignored.** **Known limit: a handler failure is never retried (message stored, 200 returned, a redelivery is skipped as duplicate). Follow-up: `handled_at` column plus a sweeper.** The follow-up logic (second reminder, Missed) skips opted-out and inactive patients, like the scheduler.** **Known limits of the follow-up, accepted for now:** (1) **Reply after Missed is not linked**: a reply that arrives after the dose became Missed finds no Pending dose and changes nothing; `DoseStatus.Late` is unused. (2) **A dose with `reminders_sent = 0` after the 10 minute grace window stays Pending forever** (the first reminder never went out): it is never escalated and never reported as Missed. (3) **A late second reminder is skipped**: after downtime a dose whose second reminder is more than 10 minutes late (`DoseEventStore.EscalationGraceMinutes`) goes to Missed without a message to the patient (the `DoseMissed` event is still written). (4) **The unwell alert can be lost**: the `PatientUnwell` outbox row is written after the safety message, so a crash between the send and the write loses the alert (same family as: a handler failure is never retried). (5) **Outbox rows are never deleted** (`outbox_messages` grows and sent rows keep their payload; a cleanup job is a follow-up). (6) **Two follow-up queries per patient per tick** (second reminder and Missed lookups) on top of the due-dose work: fine for a pilot, to be batched before scaling. (7) A second reminder is safe against double sends only with ONE Reminder instance (two racing ticks would both send). |
| Missed-dose and unwell events (migration `AddOutbox`) | **Do NOT deploy alone for alerts: the caregiver is only alerted once Care consumes topic `doses` (Care PR F).** Reminder is now also a **producer** (background `OutboxPublisher`, `Confluent.Kafka`, `Acks.All`, idempotent producer; same pattern as Care). Topic `doses` (key = patient id, header `event-type`), events `DoseMissed` and `PatientUnwell`. Table `outbox_messages` (partial index `ix_outbox_messages_unsent`; rows stay after sending). Escalation: 30 minutes after the first reminder without an answer one second reminder is sent, 30 minutes after that the dose is marked `Missed` and a `DoseMissed` row is written in the same transaction. A reply "unwell" writes a `PatientUnwell` row (best effort). Without `ConnectionStrings__kafka` the publisher is off (warning at start) and events wait in the table. Create topic `doses` if auto-create is off. Run `--migrate` before starting |
| `DoseTaken` event (no migration) | A "Taken" reply that moves a dose from Pending to Taken also writes a `DoseTaken` row to `outbox_messages` in the same transaction (topic `doses`, key = patient id, header `event-type` = `DoseTaken`; payload has ids and times only, no text or number). If that write fails, the dose is still marked Taken, the patient is still thanked and the error type is logged ("Writing the taken event failed"); the transaction is tried twice first, and the caregiver screen then shows that dose as "No record". **Deploy Care first** (migration `AddDoseStatus` + the new consumer), then Reminder: see the Care table for what happens in the other order. No new setting and no new topic |
| Redis | Not used yet (follow-up: lock for several scheduler instances) |
| Welcome message (migration `AddWelcome`) | New columns `patients.welcomed_at` (timestamptz, null = not welcomed) and `patients.welcome_attempts` (int, default 0). **The migration marks every patient that exists when it runs as welcomed (`welcomed_at = now()`), so current patients are NOT messaged.** **Deploy order: run `--migrate` BEFORE the new Reminder starts**; a new Reminder without the migration fails every tick (missing column), and if the columns existed without the backfill, every existing patient would get a welcome. The scheduler sends the template `welcome_consent` (name is a code constant in `Messaging/TemplateNames.cs`, 1 parameter: patient name; it must be approved in WhatsApp Manager with the configured language) on the **first tick after a patient reaches Reminder** (Care event `PatientRegistered`), for active, not opted-out patients. The welcome pass runs AFTER all dose reminders and follow-ups of the tick and handles at most 5 patients per tick (constant `ReminderScheduler.MaxWelcomesPerTick`), so a slow WhatsApp call can never delay a dose reminder. The Reminder's Meta HTTP client now has a 10 second timeout (also for webhook answers). A name that can never be a valid template parameter (empty or over 1024 characters) ends that welcome for good (log "Welcome skipped for good", attempts set to 5). If the message was sent but saving `welcomed_at` failed, the log says "Welcome sent but not recorded" (the next tick may send once more). **The template `welcome_consent` must be approved in WhatsApp Manager in the language set in `WhatsApp__TemplateLanguage`; until then every welcome fails and uses up its 5 attempts (each failure is logged), so approve it BEFORE patients register.** The attempt is claimed in the database first, at most 5 attempts, a failed send is retried on later ticks (log: patient id and error type only). Care events never change these two columns. **Limits:** after STOP there is no restart path (no new welcome, no opt-in yet); **a patient registered while inactive (or opted out) is NOT welcomed then, but IS welcomed the first time they are active and not opted out, even months later, because `welcomed_at` stays empty**; a welcome failing never blocks or delays dose reminders. No new setting, topic or Redis |
| Sync tables (migration `AddScheduleSync`) | `patients` (from PatientRegistered), `patient_schedules` (one row per medicine time; local wall-clock `time_of_day`, `days_of_week smallint[]`, index on `patient_id`, no foreign key so a schedule may arrive before its patient), `schedule_versions` (newest applied snapshot time per patient), `processed_events` (event ids already applied; grows forever, cleanup is a follow-up). **They hold patient names, WhatsApp numbers and medicine names**: treat the database like Care's. Run `--migrate` before starting a Reminder that has Kafka configured |

### Database and migrations

| Name | Secret? | What it is |
|---|---|---|
| `ConnectionStrings__reminder-db` | **yes** (contains a password) | Npgsql connection string to `reminder_db`. Aspire sets it for local runs |
| `ConnectionStrings__kafka` | no (no password in local or private Kafka; treat as secret if your broker needs credentials) | Kafka bootstrap servers, for example `host:9092`. Aspire sets it for local runs. If missing, the schedule reader and the outbox publisher are off. Same value as Care's |

- Outside Development the service refuses to start if the connection string is missing. `--migrate` also fails without one, and never starts the web server: it migrates and exits.
- If the service starts before `--migrate` has run, every webhook call returns 500 ("relation does not exist") and Meta retries; nothing is lost. Run `--migrate` first.
- **Migrations are a separate step:** run the service once with the argument `--migrate` (for example `dotnet DawaiSehat.Reminder.dll --migrate`); it applies pending migrations and exits. In Development they are applied automatically at startup.
- PostgreSQL 17 or newer (RDS for PostgreSQL works). No extension is needed by this service yet.

### Settings and secrets

| Name | Secret? | Needed when | What it is |
|---|---|---|---|
| `WhatsApp__UseFake` | no | always | `true` = log messages only, no Meta. Must be `false` in production |
| `WhatsApp__Token` | **yes** | `UseFake=false` | Meta permanent access token |
| `WhatsApp__PhoneNumberId` | no | `UseFake=false` | Meta phone number ID |
| `WhatsApp__VerifyToken` | **yes** | `UseFake=false` | Token you choose; Meta sends it when registering the webhook (GET `/webhook`) |
| `WhatsApp__AppSecret` | **yes** | `UseFake=false` | Meta App Secret. Used to check `X-Hub-Signature-256` on every POST `/webhook`. Without it every Meta call gets 401 |
| `WhatsApp__ApiVersion` | no | optional | Default `v25.0` |
| `WhatsApp__TemplateLanguage` | no | optional | Default `en`. Must equal the language code of the templates in WhatsApp Manager exactly |
| `Reminder__TickSeconds` | no | optional | How often the scheduler looks for due doses, in seconds. Default `30`, allowed 1 to 3600. No new secrets are needed by the scheduler |
| `Reminder__SecondReminderAfterMinutes` | no | optional | Minutes after the first reminder without an answer before the one second reminder. Default `30`, minimum 1 (checked at start) |
| `Reminder__MissedAfterSecondMinutes` | no | optional | Minutes after the second reminder without an answer before the dose is marked Missed and `DoseMissed` is written. Default `30`, minimum 1 (checked at start) |
| (none, template names are code) | - | - | Names are constants in `Messaging/TemplateNames.cs`: `welcome_consent`, `dose_reminder`, `caregiver_missed_dose`, `caregiver_unwell_alert`. Not configurable; a different name needs a code change. Name and language must match WhatsApp Manager exactly or Meta returns 400 |

With `UseFake=false` the service **refuses to start** if Token, PhoneNumberId, VerifyToken or AppSecret is empty.

Manual-test endpoints: `POST /send-message` and `POST /send-template/dose-reminder` are unauthenticated and exist **only in Development or when `WhatsApp__UseFake=true`**. In production with `UseFake=false` they return 404.  They are kept for now even though the scheduler exists; remove them before real use.

Before `UseFake=false` works, all four templates (welcome, dose reminder, missed dose, unwell alert) must be approved in WhatsApp Manager, with name and language exactly equal to the configuration above.

### Webhook behaviour that matters for the load balancer / firewall

- Public HTTPS URL for `GET` and `POST /webhook` (Meta calls it).
- `POST /webhook`: 401 = missing or wrong signature (or no `AppSecret`), 413 = body over 256 KB, 200 otherwise.
- Do not strip or re-encode the request body; the signature is checked over the raw bytes.

## Care Service (`src/DawaiSehat.Care`)

| Item | Value |
|---|---|
| Dockerfile | `src/DawaiSehat.Care/Dockerfile`. Build from the repo root: `docker build -f src/DawaiSehat.Care/Dockerfile -t dawai-care .` See "Docker images" below |
| Health endpoint | `/health/live` and `/health/ready` (checks the `care_db` connection), always on. `/health` and `/alive` remain Development only |
| Database | PostgreSQL database `care_db` (same server as `reminder_db`, own database). Tables: `caregivers`, `caregiver_claims`, `caregiver_logins`, `caregiver_tokens` (Identity; the last three stay empty for now), `patients` (unique index on `whatsapp_number`, foreign key to `caregivers`; migration `AddPatients`), `outbox_messages` (migration `AddOutbox`: id = event id, topic, key, type, payload jsonb, created_at, sent_at, attempts; partial index on unsent rows), `medications` and `medication_schedules` (migration `AddMedications`; schedule times are local wall-clock `time` in the patient's time zone, `days_of_week` is `smallint[]`). Run `--migrate` |
| Time zones | Patients are stored with IANA ids (`Asia/Karachi`; Windows ids are rejected). **The Docker image must include `tzdata`** (Linux): without it `Asia/Karachi` cannot be resolved and Care refuses to start with a message naming the zone. Alpine images need `apk add tzdata`; Debian slim images need the `tzdata` package |
| Patient edit and archive (no migration) | `PUT /patients/{id}`, `POST /patients/{id}/archive`, `POST /patients/{id}/restore` and `GET /patients?includeArchived=true`. No new setting, table, topic or Redis. Each change republishes the existing `PatientRegistered` event (new event id, `IsActive` set), so Reminder needs no new code: deploy order does not matter. Archived patients get no reminders (Reminder `patients.is_active`). `opted_out_at`, `welcomed_at` and `welcome_attempts` in Reminder are kept across archive and restore. The WhatsApp number of an archived patient stays reserved (unique index) |
| Medicines and outbox: do NOT deploy alone | Adding or deleting a patient or medicine now writes an event to the `outbox_messages` table (migration `AddOutbox`), and the publisher sends it to Kafka. **Do not deploy Care medicines/outbox without the Reminder consumer (PR `feature/reminder-schedule-sync`, now built) and a running Kafka**: without a consumer, Reminder never learns about medicines (reminders keep going for deleted ones). Events are not lost while Kafka is down: they wait in the table. Outbox rows are never deleted yet (cleanup is a follow-up): **sent rows keep the patient name and WhatsApp number in `payload` until a cleanup job exists** (follow-up). Known trade-off: the publisher stops at the first failing row to keep order, so **one permanently failing row blocks all later rows** (the `attempts` column is only counted, not used to skip or park a row). Medicine changes lock the patient row (`SELECT ... FOR UPDATE`) so one patient's snapshots are never stale; the publisher assumes **one Care instance**: several instances would need `FOR UPDATE SKIP LOCKED` when picking rows. Medicines also have database CHECK constraints (`ck_medications_*`, `ck_medication_schedules_days_of_week`); no date-horizon limits and no soft delete yet |
| Caregiver alerts (migration `AddCaregiverAlerts`) | Care is now also a **consumer** (background `AlertConsumerService`, `Confluent.Kafka`). Consumer group `care`; the client looks for new topics every 5 seconds (`topic.metadata.refresh.interval.ms`, default would be 5 minutes), so a topic that is created after the service started is picked up quickly; topic `doses` (events `DoseMissed` and `PatientUnwell` from Reminder; the event name is read from the message header `event-type`). Auto-commit is off: the offset is committed after the alert row is saved. Start position for a new group: earliest. Off (with a warning) without `ConnectionStrings__kafka`. For every event Care saves a row in `caregiver_alerts` FIRST (unique index on `source_event_id`; index on `caregiver_id, created_at desc`), remembers the event id in `processed_events`, then sends the WhatsApp template `caregiver_missed_dose` or `caregiver_unwell_alert` to the caregiver. The templates must be approved in WhatsApp Manager with the language set in `WhatsApp__TemplateLanguage`. **WhatsApp retry:** the first send counts as attempt 1 (`whatsapp_attempts`); a background job `AlertRetryService` (every 30 seconds, setting `Alerts__RetrySeconds`, minimum 1, started only when `ConnectionStrings__care-db` is set) sends again every alert with `whatsapp_sent_at` empty, at most 5 attempts in total and only for alerts younger than 24 hours, oldest first, 20 per tick. Each attempt is claimed in the database first, so overlapping ticks never send twice; **plan for ONE Care instance** (several would also be safe, but that is not tested). After the limits an alert stays on the dashboard with `whatsapp_sent_at` empty and is not retried. A caregiver without a number is never sent to (attempts are set to 5, log says "no number"). The Meta call has a 10 second timeout. **A stale or invalid `WhatsApp__Token` is NOT detected at start** (only a missing one is): every send then fails and shows as `whatsapp_sent_at` empty on the alerts, with a warning in the log (error type only). Unreadable messages and events for unknown patients are skipped with a warning (ids and offsets only); an unknown patient on a `PatientUnwell` event is logged as an **Error** (a lost safety alert must be noticed; the trade-off is that a harmless old event for a deleted patient also logs an Error). A message that keeps failing is logged as an Error after every 10th retry (the topic is blocked behind it until it succeeds) `processed_events` grows forever (clean-up is a later task). Care does not use Redis |
| Alert endpoints | `GET /alerts` (optional `unseenOnly`, `take` default 50, max 100) and `POST /alerts/{id}/seen`; both need a Bearer token |
| "Today" status (migration `AddDoseStatus`) | New table `dose_status` (primary key `patient_id, scheduled_at`, check constraint on `status` = `Taken` or `Missed`, foreign key to `patients`). The alert consumer (group `care`, topic `doses`) now also handles `DoseTaken`. **Alerts do not depend on this table:** for `DoseMissed` the alert transaction (`processed_events` + `caregiver_alerts`) is unchanged, and the Missed status row is written AFTER it, best effort (a failure is logged as an Error with ids and error type, the alert, the WhatsApp message and the offset are not affected). `DoseTaken` is a plain status write together with `processed_events`; Taken beats Missed whatever the arrival order. **Deploy order: run the Care `--migrate` and start the new Care BEFORE Reminder publishes `DoseTaken`.** (1) New Care without its migration: `DoseMissed` still alerts (the status write fails and is logged), but a `DoseTaken` fails with "relation dose_status does not exist", which is retried and BLOCKS the topic (alerts behind it wait; error log after every 10th try) until the migration is run. (2) Reminder before Care: an OLD Care treats an unknown event type as unreadable, logs a warning (topic, partition, offset), commits the offset and goes on, so nothing blocks, but those `DoseTaken` events are lost for good and the screen shows those doses as "No record". No new setting, no new topic, no Redis |
| Today endpoint | `GET /today` (Bearer token): the caregiver's active patients with today's doses (local day of the patient's time zone, built from the CURRENT medicine schedules and merged with `dose_status`). Status `Taken` or `Missed` from the table; otherwise `Upcoming` (future), `Waiting` (up to 75 minutes after the dose time: 30 + 30 minutes of Reminder timers + 10 minutes grace + 5 minutes slack, a constant in Care, change it together with `Reminder__SecondReminderAfterMinutes` and `Reminder__MissedAfterSecondMinutes`) or `NoRecord` (neutral, shown as "No record"). **"No record" is not "Missed":** a dose where the patient reported unwell, an opted-out patient, a medicine added after its time today, Reminder being down and a lost `DoseTaken` or `DoseMissed` event all end as "No record". The Care alerts stay the source for Unwell and Missed. **Deleting or changing a medicine removes that dose from today's screen** (the plan is built from the current schedules). Needs the time zone data (`tzdata`) like the rest of Care |
| Npgsql error detail | **Never enable `Include Error Detail`** in the connection string: it puts row values (patient phone numbers) into exception messages and logs |
| Logging | `Microsoft.EntityFrameworkCore.Update` is set to `Critical` in `appsettings.json` so expected 409 (duplicate number) is not logged as an error. Keep it when you override logging settings |
| Kafka | Care is a producer (background `OutboxPublisher`, `Confluent.Kafka`, `Acks.All`, idempotent producer). Needs a Kafka container (locally Aspire starts it). Topics `care.patients` and `care.medications`, message key = patient id; ordering per patient needs one partition per key (default hashing does it). Create the topics with at least 1 partition, or allow auto-create. Event type is also in the message header `event-type`. Without `ConnectionStrings__kafka` the publisher stays off and logs a warning (events wait in `outbox_messages`) |
| Reminder scheduler (migration `AddDoseEvents`) | Background job `ReminderScheduler` (hosted service, runs in the same process; started only when `ConnectionStrings__reminder-db` is set). Every tick it creates one `dose_events` row per patient and time (unique index on `patient_id, scheduled_at`; partial index on `scheduled_at` where `status = 'Pending'`) and sends the `dose_reminder` template through the same sender as the webhook (`UseFake=true` logs only). Grace window 10 minutes (constant in code): a reminder is never sent later than that. New column `patients.opted_out_at` (set by the STOP reply in a later PR; Care events never change it). **`dose_events` holds medicine names**. Logs contain counts, patient ids and dose ids only. **Run exactly one Reminder instance for now**: with two, both could send the same reminder; the unique index keeps one dose row, not one message. A Redis lock (or `FOR UPDATE SKIP LOCKED`) is the follow-up before scaling out. **Known limitations:** (1) the dose row's `medicines` text is frozen when the row is created: a medicine added later for the same time gets no reminder for that dose if one was already sent (it is included from the next day). (2) Patients are handled one after the other, so a slow WhatsApp sender delays the patients behind it inside the 10 minute grace window. Run `--migrate` before deploying this version |
| Redis | Not used yet (follow-up: lock for several scheduler instances) |
| Endpoints | `POST /auth/signup`, `POST /auth/login`, `GET /me`, `POST /patients`, `GET /patients`, `GET /patients/{id}`, `POST /patients/{id}/medications`, `GET /patients/{id}/medications`, `DELETE /patients/{id}/medications/{medId}` (all except signup and login need a Bearer token). New: setting `ConnectionStrings__kafka`, topics above, table `outbox_messages` |

### Settings and secrets

| Name | Secret? | What it is |
|---|---|---|
| `ConnectionStrings__care-db` | **yes** (contains a password) | Npgsql connection string to `care_db`. Aspire sets it for local runs |
| `ConnectionStrings__kafka` | no (no password in local or private Kafka; treat as secret if your broker needs credentials) | Kafka bootstrap servers, for example `host:9092`. Aspire sets it for local runs. If missing, the outbox publisher is off |
| `Jwt__SigningKey` | **yes** | Key that signs login tokens. At least 32 characters, random. If it leaks, anyone can forge a login; changing it logs everybody out. The service **refuses to start** if it is missing or shorter than 32 characters |
| `Jwt__Issuer` | no | Token issuer name, for example `dawai-sehat-care`. **Must be set outside Development** (only `appsettings.Development.json` has a default). Required |
| `Jwt__Audience` | no | Token audience name, for example `dawai-sehat`. **Must be set outside Development.** Required |
| `Jwt__ExpiresMinutes` | no | Token lifetime in minutes, must be above 0. **Set it outside Development** (the code default is `60`; Development file also says `60`). Tokens are refused 30 seconds after they expire |
| `Cors__AllowedOrigins__0` (and `__1`, ...) | no | Addresses of the dashboard that may call Care from a browser, for example the address the built `web/` is served from (scheme, host and port, no trailing slash). Empty or missing (the default outside Development) = no origin allowed, no CORS headers. `*` is refused at start. Only GET, POST and DELETE with the headers Authorization and Content-Type are allowed; no cookies |
| `WhatsApp__UseFake` | no | `true` (the default) sends nothing; `false` sends caregiver alerts through Meta. With `false` the service **refuses to start** if `WhatsApp__Token` or `WhatsApp__PhoneNumberId` is missing |
| `WhatsApp__Token` | **yes** | Meta access token (same value as Reminder's). Only needed when `UseFake` is false |
| `WhatsApp__PhoneNumberId` | no | Meta phone number id (same as Reminder's). Only needed when `UseFake` is false |
| `Alerts__RetrySeconds` | no | How often the WhatsApp retry job runs, in seconds. Default 30, minimum 1 (maximum 3600). The service refuses to start with a value outside this range |
| `WhatsApp__ApiVersion` | no | Meta Graph API version, default `v25.0` |
| `WhatsApp__TemplateLanguage` | no | Language code of the templates in WhatsApp Manager, default `en`. Must match exactly |

- **Migrations are a separate step**, same as Reminder: run the service once with `--migrate` (for example `dotnet DawaiSehat.Care.dll --migrate`); it applies pending migrations and exits. In Development they are applied at startup.
- Outside Development the service refuses to start without `ConnectionStrings__care-db`; `--migrate` also fails without it.
- Login lockout: 5 wrong passwords lock the account for 15 minutes (stored in the database, so it works with several instances).
- If the service starts before `--migrate` has run, signup and login return 500 ("relation does not exist"). Run `--migrate` first.
- Signup and login cap sizes (password 128, email 254, name 100 characters) before hashing.
- **Known follow-up: rate limiting** on `/auth/login` and `/auth/signup` (per IP) is not done yet. Lockout protects single accounts only. Login also does a dummy password check for unknown emails, which narrows but does not remove timing differences.
- Reminder will later validate these tokens, so it will need the same `Jwt__SigningKey`, `Jwt__Issuer` and `Jwt__Audience`. Not needed yet.

## Prescription Service (`src/DawaiSehat.Prescription`), skeleton only

Nothing user-visible yet: the service starts, checks Care's login token, has its own database and answers `GET /prescriptions` (an empty list). Photo upload and Gemini photo reading come in later pull requests. The medicine catalog data and the seed command exist now (see the rows below).

| Item | Value |
|---|---|
| Dockerfile | `src/DawaiSehat.Prescription/Dockerfile`. Build from the repo root: `docker build -f src/DawaiSehat.Prescription/Dockerfile -t dawai-prescription .` Same base image, user, port 8080 and probes as the other two (see "Docker images" below) |
| Health endpoint | `/health/live` and `/health/ready` (checks the `prescription_db` connection), always on. `/health` and `/alive` remain Development only |
| Database | PostgreSQL database `prescription_db` (same server as the other two, own database). Tables `medicine_catalog`, `prescriptions`, `prescription_items`, `extraction_runs` (migration `InitialCreate`). The catalog is empty until `--seed-catalog` has run. **`prescriptions` will hold prescription photos (bytes, up to 5 MB each) and medicine names**: treat the database like Care's, and plan its backups and size |
| Extensions | The migration creates the extensions `vector` (pgvector) and `pg_trgm` (`CREATE EXTENSION IF NOT EXISTS`), so the database user that runs `--migrate` needs the right to create them. **Check before the first deploy (these RDS details were NOT verified by Claude; see the AWS documentation for RDS for PostgreSQL):** that your engine version offers both extensions, whether your parameter group restricts extensions, and which role may run `CREATE EXTENSION`. If the migration fails on this, an admin user can run `CREATE EXTENSION vector;` and `CREATE EXTENSION pg_trgm;` once by hand, then `--migrate` can be run again |
| Kafka, Redis | Not used yet. Prescription neither sends nor reads events in this version |
| Medicine catalog | CSV `Data/Catalog/medicines.csv` (194 rows) is built into the DLL, so it is inside the image. **Drafted by Claude from general knowledge, NOT medically reviewed: the owner must review it before real use.** Load it with the image argument `--seed-catalog` (see "Run migrations from the image"). Order: `--migrate` first, then `--seed-catalog` (the seed does NOT migrate and fails with "relation does not exist" otherwise). Safe to run again: rows are upserted by their unique key, rows removed from the CSV are not deleted. **A row is embedded again when its embedding is empty or the new column `embedding_model` differs from the generator in use (so switching from the fake generator to Gemini re-embeds everything); a changed row text clears both.** Run ONE seeder at a time (no lock). `--migrate` and `--seed-catalog` cannot be combined: run them one after the other. A failed seed prints a short message and exits with code 1 (log: error type only). Needs migration `AddEmbeddingModel` Needs the connection string and the three Jwt settings (validated at start) |
| Embeddings | During `--seed-catalog`: with `Gemini__ApiKey` set, each row is embedded with `gemini-embedding-001` (768 numbers) through the Gemini REST API (outbound HTTPS to `generativelanguage.googleapis.com`, 60 s per attempt (120 s in total, raised from the 10 s default of the shared resilience handler for this client only), batches of 50 rows). **Without a key the seed still works and logs "embeddings skipped (no Gemini key)"; the embedding column stays empty** (spelling search with `pg_trgm` works, the vector match does not). Run the seed again after adding the key. The embeddings need a billing-enabled or free-tier key: Claude did not test the real service, only a fake HTTP handler. No vector index yet (194 rows do not need one) |
| Endpoints | `GET /prescriptions` (Bearer token; returns only the prescriptions of the caregiver in the token's `sub` claim) and the health endpoints |
| Local PostgreSQL image | The AppHost now starts PostgreSQL from `pgvector/pgvector:pg17` instead of `postgres:17` (same major version, same data folder, so the existing local data volume keeps working; the first start pulls the new image). The Testcontainers tests use the same image. In the cloud use RDS, not this image |

| Name | Secret? | What it is |
|---|---|---|
| `ConnectionStrings__prescription-db` | **yes** (contains a password) | Npgsql connection string to `prescription_db`. Aspire sets it for local runs. Never enable `Include Error Detail` |
| `Jwt__SigningKey` | **yes** | **The SAME value as Care's.** Prescription only checks tokens that Care signed; with another value every call gets 401. At least 32 characters; the service refuses to start otherwise |
| `Jwt__Issuer` | no | The same value as Care's. Required outside Development |
| `Jwt__Audience` | no | The same value as Care's. Required outside Development |
| `Gemini__ApiKey` | **yes** | Gemini API key. **Only needed to make embeddings (seed) and, in later pull requests, to read photos; not needed to start the service.** Sent in the header `x-goog-api-key`, never logged, never in a URL |
| `Gemini__EmbeddingModel` | no | Optional, default `gemini-embedding-001` |
| `Embeddings__UseFake` | no | `true` = fake embeddings made from letter trigrams, no Gemini. **For development and tests only: the service REFUSES to start with it in the Production environment** (the vectors know spelling, not meaning) |
| `Cors__AllowedOrigins__0` (and `__1`, ...) | no | Dashboard addresses allowed to call Prescription from a browser (same rules as Care: no trailing slash, `*` refused, empty = no CORS). Methods GET, POST, PUT, DELETE; headers Authorization and Content-Type; no cookies |

- **Migrations are a separate step**, like the other services: run the image once with `--migrate` (see "Run migrations from the image"). It also needs the three Jwt settings, because they are validated at start.
- If the service starts before `--migrate` has run, `/prescriptions` returns 500 ("relation does not exist").

## Dashboard (`web/`)

A static React app (Vite). It has no server of its own: after the build you serve the files in `web/dist/` from any static host (not deployed by Claude).

| Step | Command |
|---|---|
| Build (needs Node 24 / npm 11) | `cd web` then `npm ci && npm run build` (output in `web/dist/`) |
| Tests | `npm test` |

| Build variable | Secret? | Meaning |
|---|---|---|
| `VITE_CARE_API_URL` | no | Public address of the Care service, for example `https://care.example.test` (no trailing slash). It is read **at build time** and written into the JavaScript files, so set it when you run `npm run build`; changing it later needs a new build. **Required for a production build**: the app stops with an error if it is empty (the `http://localhost:5070` default is for `npm run dev` only). Never put a secret in a `VITE_` variable: everything with that prefix is public |

- The browser calls Care directly, so Care must allow the dashboard address: set `Cors__AllowedOrigins__0` on Care (see the Care table) to the address the dashboard is served from. Without it the browser blocks every call (login shows "Cannot reach the server").
- Use HTTPS for both addresses outside local work; the login token is sent in a header.
- The login token is kept in memory and `sessionStorage` only (gone when the tab closes).
- No Docker image, no Kafka and no Redis for the dashboard.

## Docker images (all three services)

Build from the **repository root** (the services reference `DawaiSehat.Contracts` and `DawaiSehat.ServiceDefaults`):

```
docker build -f src/DawaiSehat.Care/Dockerfile -t dawai-care .
docker build -f src/DawaiSehat.Reminder/Dockerfile -t dawai-reminder .
docker build -f src/DawaiSehat.Prescription/Dockerfile -t dawai-prescription .
```

| Item | Value |
|---|---|
| Base images | build `mcr.microsoft.com/dotnet/sdk:10.0`, run `mcr.microsoft.com/dotnet/aspnet:10.0` (Debian) with `tzdata` installed (so `Asia/Karachi` resolves) |
| User | Non-root (`app`, uid 1654) |
| Port | Container listens on **8080**, plain HTTP (`ASPNETCORE_URLS=http://+:8080`). TLS ends at the load balancer. The log line "Failed to determine the https port for redirect" is expected and harmless |
| Environment | `ASPNETCORE_ENVIRONMENT=Production` is the image default. No secrets are in the image; pass every setting as an environment variable (names in the tables above) |
| Liveness probe | `GET /health/live`: 200 `Healthy` while the process runs. Checks no dependency, so a database outage does not restart the container. Use as the container health check |
| Readiness probe | `GET /health/ready`: 200 `Healthy` when the service can open a connection to its own database, 503 `Unhealthy` otherwise. The body is only that one word (no error text, no host names). Use as the load balancer target group health check |
| Not in the image | No Kafka, Redis or database. Kafka and Redis are not part of the probes |

### Run migrations from the image

`--migrate` applies pending migrations and exits (exit code 0 = done; it never starts the web server). Run it before the new version starts. The connection string is a secret: take it from your secret store, never type it into a file.

```
# Reminder
docker run --rm -e "ConnectionStrings__reminder-db=<connection string>" dawai-reminder --migrate

# Care: ALSO needs the three Jwt settings, because they are validated at start, before --migrate runs
docker run --rm \
  -e "ConnectionStrings__care-db=<connection string>" \
  -e "Jwt__SigningKey=<secret, at least 32 characters>" \
  -e "Jwt__Issuer=<issuer>" -e "Jwt__Audience=<audience>" \
  dawai-care --migrate

# Prescription: same three Jwt settings as Care (the SAME values), because they are validated at start
docker run --rm \
  -e "ConnectionStrings__prescription-db=<connection string>" \
  -e "Jwt__SigningKey=<same secret as Care>" \
  -e "Jwt__Issuer=<issuer>" -e "Jwt__Audience=<audience>" \
  dawai-prescription --migrate

# Prescription: load the medicine catalog AFTER --migrate (add -e "Gemini__ApiKey=<secret>" to also create embeddings)
docker run --rm \
  -e "ConnectionStrings__prescription-db=<connection string>" \
  -e "Jwt__SigningKey=<same secret as Care>" \
  -e "Jwt__Issuer=<issuer>" -e "Jwt__Audience=<audience>" \
  dawai-prescription --seed-catalog
```

Without the Jwt settings Care's `--migrate` stops with "Jwt:SigningKey must be set". The container must reach the database (same network or security group). In ECS this is a one-off task run with the same task definition and the command override `--migrate`.
