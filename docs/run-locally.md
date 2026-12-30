# Run Dawai Sehat on your computer

This page shows how to start the whole app (Care, Reminder, Kafka, PostgreSQL and the dashboard) on one Windows computer, with a **fake WhatsApp**. No Meta account is needed.

## 1. What you need

- .NET 10 SDK (`dotnet --version` shows `10.x`)
- Docker Desktop, **running** (PostgreSQL, Kafka and Redis start in Docker)
- Node 24 and npm (`node -v`)
- git
- About 5 GB of free disk space (Docker images, the database volume, the browser for the e2e test)

## 2. First-time setup

```
git clone <repository url>
cd "Dawai Sehat"
dotnet tool restore
dotnet user-secrets set "Jwt:SigningKey" "<random text, at least 32 characters>" --project src/DawaiSehat.Care
dotnet user-secrets set "Jwt:SigningKey" "<same value as Care>" --project src/DawaiSehat.Prescription
cd web
npm ci
```

- `dotnet tool restore` installs the pinned `dotnet-ef` tool.
- The JWT key signs the login tokens. Make up a long random text. Never write it in a file that goes to git.
- The Prescription service only checks tokens that Care signed, so it needs the **same** key. With another value every call gets 401.
- The Meta secrets (`WhatsApp:Token`, `WhatsApp:PhoneNumberId`, `WhatsApp:VerifyToken`, `WhatsApp:AppSecret`) are **optional**. You only need them to talk to the real WhatsApp (`WhatsApp:UseFake=false`). Set them the same way with `dotnet user-secrets set ... --project src/DawaiSehat.Reminder`. Never commit them.

## 3. Start everything

Terminal 1 (backend, from the repository root):

```
dotnet run --project src/DawaiSehat.AppHost --launch-profile http
```

Terminal 2 (dashboard):

```
cd web
npm run dev
```

Then open http://localhost:5173 and sign up.

The first start downloads Docker images and takes a few minutes. PostgreSQL now runs from the image `pgvector/pgvector:pg17` (PostgreSQL 17 plus the `vector` extension that Prescription needs), so the first start after this change pulls that image. Your existing data volume stays and keeps working (same major version, same data folder). Wait until the Aspire dashboard shows all resources as `Running`.

Redis also starts with the AppHost (one more container, image `redis`, no data volume). Reminder uses it only for the scheduler lock, which lets several Reminder instances run without sending a reminder twice (`docs/decisions/003-redis-scheduler-lock.md`). You do not need to do anything. If Redis is slow to start or stopped, Reminder still sends reminders: it logs the warning "Scheduler lock unavailable, running the tick without it" and runs the tick anyway.

### Rate limits are off when you run through the AppHost

Care limits login (5 per minute per address), signup (3 per hour per address) and other calls (60 writes and 300 reads per minute per caregiver). The e2e test and the demos sign up and log in many times from one computer, so the AppHost sets all four limits to 0 (= off) for Care in `src/DawaiSehat.AppHost/Program.cs`. Nothing to do for `npm run e2e`.

If you start Care yourself (`dotnet run --project src/DawaiSehat.Care`), the strict defaults apply. Switch them off with environment variables before you start it:

```
$env:RateLimiting__Login__PerMinute = "0"
$env:RateLimiting__Signup__PerHour = "0"
$env:RateLimiting__Writes__PerMinute = "0"
$env:RateLimiting__Reads__PerMinute = "0"
```

To see the limit work, set one of them to a small number (for example `RateLimiting__Login__PerMinute = "2"`): the third login in a minute answers 429 and the dashboard says "Too many attempts. Please wait a minute and try again."

### Where are the services?

Open the Aspire dashboard: http://localhost:15144 (the AppHost prints a link with a login token). The page **Resources** lists every service with its address.

Usual addresses with the `http` launch profile:

| Service | Address |
|---|---|
| Aspire dashboard | http://localhost:15144 |
| Care (the dashboard talks to it) | http://localhost:5070 |
| Reminder (the webhook is here) | http://localhost:5069 |
| Prescription (upload and photo reading, needs a Care token, see below) | http://localhost:5071 |
| React dashboard | http://localhost:5173 |

Check a service: open `http://localhost:5070/health/ready`. `Healthy` means it works and its database answers.

Stop with `Ctrl+C` in each terminal. The Docker containers stay; the next start is faster. Your data stays in the Docker volume.

### Try a prescription upload (Prescription)

Without a Gemini key the service has no reader and an upload answers 503. To try it locally with the fake reader (it ignores the photo and returns three fixed medicines), switch it on with an **environment variable** before starting the AppHost (PowerShell: `$env:PrescriptionReader__UseFake = "true"`). Do not pass it as a command-line option: in this setup command-line options were not read. The fake reader is refused in Production. For the real reader set `dotnet user-secrets set "Gemini:ApiKey" "<your key>" --project src/DawaiSehat.Prescription` (not tested against the real service in CI).

Get a token from Care (log in), then upload any small JPEG or PNG (max 5 MB; the file must really be an image, a renamed text file is refused):

```powershell
$login = Invoke-RestMethod -Method Post -Uri http://localhost:5070/auth/login -ContentType "application/json" -Body '{"email":"<your email>","password":"<your password>"}'
curl.exe -s -X POST http://localhost:5071/prescriptions -H "Authorization: Bearer $($login.accessToken)" -F "file=@photo.jpg;type=image/jpeg"
```

The answer is 201 with `status` `Ready` and the items (Metformin, Amlodipine, Panadol). Then `GET /prescriptions`, `GET /prescriptions/{id}`, `GET /prescriptions/{id}/image` and `DELETE /prescriptions/{id}` work with the same token. Each item has a `match` (catalog brand, generic, strength, form, `confidence`, `lowConfidence`, `strengthMismatch`, `strengthUnverified`, `formMismatch`) or `null`. Matches appear only after the catalog is seeded (next section). With the fake reader the spelling-only matcher is used, even when a Gemini key is set; with a key the search also embeds the names with Gemini, so for a fully offline try also set `$env:Embeddings__UseFake = "true"` for both the seed and the service. The confirm step exists (`POST /prescriptions/{id}/items/{itemId}/status`, `POST /prescriptions/{id}/confirm`); the dashboard screen is described in the next section. More than 20 uploads per day (`Prescriptions:DailyUploadLimit`) give 429.

### Try the Prescriptions screen (dashboard)

1. Before starting the AppHost, set the fake reader in the same PowerShell window (`$env:PrescriptionReader__UseFake = "true"`) or use a real Gemini key. The dashboard address is already allowed for Prescription in Development (checked in a real browser on 22 Dec 2026), so no CORS setting is needed locally. Then start the AppHost and the dashboard as usual.
2. Log in, add a patient (it must stay active) and open **Prescriptions** in the menu (the item is hidden if `VITE_PRESCRIPTION_API_URL` is empty in a production build; `npm run dev` uses `http://localhost:5071` by default).
3. Choose any JPEG or PNG up to 5 MB and press **Upload and read**. With the fake reader the answer comes at once and has three fixed medicines (Metformin, Amlodipine, Panadol); with Gemini it can take up to 30 seconds. The photo itself is ignored by the fake reader.
4. In the review screen choose the patient, check each medicine against the photo, tick "I checked this medicine against the prescription" and press **Add to patient**. The medicine then appears on the patient page. Reject the ones you do not want, then press **Confirm prescription**. Catalog suggestions appear only after the catalog is seeded (next section); without it every item says "No catalog match".
5. The fake reader gives no dose pattern, so times and dose are empty on purpose: you fill them in. A real prescription that says "1+0+1" prefills the times 08:00 and 20:00 as a suggestion.

### Load the medicine catalog (Prescription)

The Prescription database has the table `medicine_catalog` but it is empty until you seed it. With the stack running once (the AppHost has created `prescription_db` and applied the migration), run in another terminal:

```
dotnet run --project src/DawaiSehat.Prescription -- --seed-catalog
```

It reads `src/DawaiSehat.Prescription/Data/Catalog/medicines.csv`, saves the rows and exits. It is safe to run again (no duplicates). Run only one seeder at a time. Rows are embedded again when the embedding model changes (for example fake first, Gemini later), so switching is just: set the key and run the seed again. Do not combine it with `--migrate`; the fake generator is refused in Production. The connection string must be set (`dotnet user-secrets set "ConnectionStrings:prescription-db" "<connection string>" --project src/DawaiSehat.Prescription`), and the three Jwt secrets from step 2, because the service validates them at start.

On a free Gemini key the first seed can stop half way with `status 429` or a timeout (seen on 21 Dec 2026: 100 of 194 rows embedded). Wait a few minutes and run the same command again: it only embeds the rows that are still missing.

Embeddings need a Gemini key: `dotnet user-secrets set "Gemini:ApiKey" "<your key>" --project src/DawaiSehat.Prescription`. **Without a key the seed still works and logs "embeddings skipped (no Gemini key)"**; the embedding column stays empty and you can run the seed again later. To try the whole path without a key, run with the fake generator, switched on with an **environment variable** (PowerShell: `$env:Embeddings__UseFake = "true"`, then the same `dotnet run ... -- --seed-catalog`; spelling-based vectors, for development only). Tested by hand on 17 Dec 2026: 194 rows, 194 embeddings. Do not pass it as a command-line option (`--Embeddings:UseFake=true`): in this setup command-line options were not read by the service, so no generator was registered and the embeddings were skipped. The catalog is a draft, not medically reviewed (see `Data/Catalog/README.md`).

## 4. Fake WhatsApp

With `WhatsApp__UseFake=true` (the default in this setup) no message leaves your computer. The "sent" messages are only written in the log of the service. You can see them in the Aspire dashboard, page **Console logs**, of `reminder` and `care`. The log shows counts and ids, never phone numbers or text.

Use only placeholder numbers like `92XXXXXXXXXX` or `920000000002`. Never type a real number into a test.

## 5. Short timers for a demo

Real timers are 30 minutes (second reminder) and 30 more minutes (Missed). For a demo set these environment variables **before** you start the AppHost. They are not saved anywhere.

PowerShell:

```
$env:WhatsApp__UseFake = "true"
$env:Reminder__SecondReminderAfterMinutes = "1"
$env:Reminder__MissedAfterSecondMinutes = "1"
$env:Reminder__TickSeconds = "5"
$env:Alerts__RetrySeconds = "5"
$env:WhatsApp__AppSecret = "any-test-text"
dotnet run --project src/DawaiSehat.AppHost --launch-profile http
```

Git Bash: use `export Name=value` instead of `$env:Name = "value"`.

- With these timers: first reminder at the dose time, second reminder 1 minute later, Missed 1 minute after that, and the caregiver alert a few seconds later.
- `WhatsApp__AppSecret` is the key that signs the webhook calls. Use any text, and use the **same** text when you simulate a reply (next part).
- If you start the AppHost from Visual Studio, set the same variables in the launch profile of your computer, not in a file that goes to git.

## 6. Simulate a patient reply

The real WhatsApp calls `POST /webhook` on Reminder and signs the body (`X-Hub-Signature-256 = sha256=` + HMAC-SHA256 of the body with the app secret). The script `web/e2e/send-reply.mjs` does the same:

```
cd web
$env:REMINDER_URL = "http://localhost:5069"
$env:TEST_APP_SECRET = "any-test-text"        # same as WhatsApp__AppSecret of the AppHost
node e2e/send-reply.mjs 920000000002 "le li"
```

- `920000000002` is the patient's number as you entered it in the dashboard.
- `Webhook answered 200` = accepted. `401` = the secret is not the same as the one Reminder runs with.
- Try these texts: `le li` (Taken), `baad mein` (Later), `seene mein dard` (Unwell, caregiver gets an alert), `STOP` (patient is opted out), then `START` (reminders are back on).
- A reply only changes a dose that is **Pending**, that is, after its reminder was sent (in the last 2 hours).

## 7. Run the tests

```
dotnet build
dotnet test                                       # all tests; integration tests need Docker running
dotnet test --filter "Category!=Integration"      # only the fast tests, no Docker
cd web
npm test                                          # dashboard unit tests (Vitest), no backend needed
```

### End-to-end test (Playwright, real browser)

It clicks through the dashboard like a caregiver. It needs the stack from part 3 and 5 **already running** (AppHost with short timers, `npm run dev`). It takes 6 to 8 minutes because it waits for the dose timers.

First time only: `npx playwright install chromium` (inside `web/`).

```
cd web
$env:REMINDER_URL = "http://localhost:5069"
$env:TEST_APP_SECRET = "any-test-text"
npm run e2e          # fast run, report in web/playwright-report
npm run e2e:demo     # slow run with highlights, records a video (see docs/demo-script.md)
```

Optional variables: `WEB_URL` (default `http://localhost:5173`), `PATIENT_NUMBER` (default: a random placeholder number, because a number can be used only once).

Screenshots go to `web/e2e-output/screenshots/`, the video to `web/e2e-output/video/`. These folders are ignored by git.

## 8. Troubleshooting

**PostgreSQL does not start, the log says `initdb: directory ... exists but is not empty`.**
The data volume is in a broken state (for example after the computer was switched off while the database wrote). Remove the volume and start again:

```
docker ps -a                      # the postgres container must be stopped or removed first
docker volume ls                  # find the name, for example dawaisehat.apphost-<id>-postgres-data
docker volume rm <name>
```

**This deletes all local data** (caregivers, patients, medicines, alerts). Kafka and the code are not touched. The databases are created again at the next start.

**A port is already used (5069, 5070, 5173, 15144).**
Another program or an old run still uses it. Find it with `netstat -ano | findstr :5070`, then stop that process (`taskkill /PID <pid> /F`). The dashboard needs exactly 5173 (Care allows only this origin).

**Docker is not running / "Cannot connect to the Docker daemon".**
Start Docker Desktop, wait until it says "running", start the AppHost again.

**No disk space.**
Docker images and volumes grow. Run `docker system df`; remove what you do not need with `docker image prune`. Do not remove the PostgreSQL volume unless you accept losing the data.

**The dashboard says "Cannot reach the server".**
Care is not running, or the dashboard looks at the wrong address. Open `http://localhost:5070/health/ready`. If Care is on another port, create `web/.env.local` with `VITE_CARE_API_URL=http://localhost:<port>` and restart `npm run dev`.

**The browser console says a CORS error.**
Care allows only the origins in `Cors:AllowedOrigins` (Development: `http://localhost:5173`). Open the dashboard on exactly that address, not `127.0.0.1` and not another port.

**Care stops at start with a message about `Jwt:SigningKey`.**
The key is missing or shorter than 32 characters. Run the `dotnet user-secrets set "Jwt:SigningKey" ...` command from part 2, or set the environment variable `Jwt__SigningKey` for the AppHost.

**Webhook answers 401.**
The signature does not match. The secret in `TEST_APP_SECRET` must be exactly the `WhatsApp__AppSecret` that the AppHost was started with. Restart the AppHost after you change it.

**The dose times are wrong on Windows (TZ gotcha).**
The patient's time zone is `Asia/Karachi` (UTC+5, no daylight saving). The time zone of your Windows computer does not matter. When you need "Karachi time in 2 minutes" in a script, compute it from UTC plus 5 hours (the e2e test does this). Do not trust the `TZ` variable or the local clock of the computer.

**Real Meta (`WhatsApp__UseFake=false`): the services log `FormatException` at every tick.**
This happens when you copy values from `dotnet user-secrets list` into environment variables on Windows. Each line ends with an invisible carriage-return character (`\r`), and .NET refuses it in the `Authorization` header. Remove it when you copy (for example `tr -d '\r'`), or set the secrets with `dotnet user-secrets set` for each project instead of copying them into environment variables.

**Real Meta: every send fails with `Unauthorized`, `code=190`, `OAuthException`.**
The WhatsApp access token is expired or wrong. Temporary tokens from Meta's API Setup page last about 24 hours. Make a new token (a System User token does not expire), then run `dotnet user-secrets set "WhatsApp:Token" "<new token>" --project src/DawaiSehat.Reminder` (and for Care, if you set it there) and restart the AppHost. The service logs show only the Meta error code and type, never the token.

**Real Meta: the patient's safety text after an unwell reply does not arrive.**
That message is free text. Meta delivers free text only if the patient wrote to your business number in the last 24 hours. Template messages (reminders, caregiver alerts) have no such limit.

**A dose never gets a reminder.**
Reminders are sent only within 10 minutes after the dose time (no late catch-up). If you added the medicine after the time, use a time a few minutes ahead.

**Prescription: `relation "medicine_catalog" already exists` when the service or `--migrate` starts.**
Your local `prescription_db` was created from an older version of the first migration (it was replaced before release). The database only had empty tables at that time, so drop and recreate it: in the Postgres container run `drop database prescription_db;` and `create database prescription_db;`, then start the AppHost again (it applies the migrations). Only do this when the database holds nothing you need.
