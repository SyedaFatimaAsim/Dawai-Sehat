# Dawai Sehat: Test report

Date of the runs: 12 Dec 2026 (end to end); the .NET counts in section 4 are from 15 and 16 Dec 2026. Built from `docs/testing/test-plan.md`, which lists every test case (ID, scenario, expected result, status, test name).

## 1. Scope

Tested: the Reminder service (WhatsApp send, webhook, reply parsing, scheduler, follow-up, Missed, outbox), the Care service (login, patients, medicines, outbox, alerts, today view), the Kafka consumers on both sides, health endpoints, the React dashboard, and one end-to-end click-through of the whole reminder loop.

The Prescription service has a database with the `vector` extension, token check, health, CORS, photo upload with reading (fake reader; the Gemini reader only against a fake HTTP handler, never the real service) and its list, get, image and delete endpoints, the confirm step (item status and confirm, with the row lock), plus the medicine catalog data and its embeddings plumbing (CSV reader, seed, fake and Gemini embedding generators; Gemini only against a fake HTTP handler, never the real service) and only that is tested (PX-01 to PX-213; PX-45 to PX-49 are unused numbers). Matching of read medicines against the catalog (retrieval, matcher, safety rules) is tested with fake embeddings and a fake HTTP handler for Gemini (PX-164 to PX-198).

Not built, so not tested: a dashboard screen for prescriptions, the real Gemini vision call (not run in CI), Gateway, voice notes. Their rows in the plan (RX-*, DS-09, WH-09, SF-02 to SF-06 and others) have the status Planned.

## 2. Environment

| Item | Value |
|---|---|
| Runtime | .NET 10, xUnit and FluentAssertions |
| Database | PostgreSQL in Docker, started per test class with Testcontainers (Docker Desktop must run). The Prescription tests use the image `pgvector/pgvector:pg17`, because plain PostgreSQL has no `vector` extension |
| Redis | A throwaway `redis:7-alpine` container (Testcontainers) for the scheduler lock tests (RM-108 to RM-110); Docker must run |
| Kafka | Not started by the .NET tests. Producers and consumers are tested with fake producers and consumers; the real broker is used only in the end-to-end run under Aspire |
| WhatsApp | `FakeWhatsappSender` and fake HTTP handlers. No call to Meta, no real phone number (placeholders like `920000000001`) |
| Time | A fixed clock (`TimeProvider`) in tests that depend on the time |
| Dashboard | Vitest with jsdom and a fake `fetch` |
| End to end | Playwright (Chromium) against the real stack started by Aspire, fake WhatsApp, timers of 1 minute |
| CI | `.github/workflows/ci.yml`: restore, build, `dotnet test` on every pull request and on pushes to master. The web tests and the end-to-end test do not run in CI |

## 3. How to run

```
dotnet test                                       # all .NET tests, Docker must be running
dotnet test --filter "Category!=Integration"      # only fast tests, no Docker
cd web && npm test                                # dashboard tests
cd web && npm run e2e                             # end-to-end test, needs the stack running (docs/run-locally.md)
```

## 4. Results

| Area | Tests | Passed | Failed | How it was measured |
|---|---|---|---|---|
| Reminder (`tests/DawaiSehat.Reminder.Tests`) | 559 | 559 | 0 | `dotnet test`, 30 Dec 2026 (33 new for the retry of failed reply handlers, RM-148 to RM-168, on top of 62 new for the STOP restart path and Urdu STOP words, RM-135 to RM-147, on top of 33 new for data cleanup, RM-123 to RM-134, on top of 25 new since 15 Dec: scheduler lock, tick budget, Redis lock, two schedulers, two publishers, producer settings) |
| Care (`tests/DawaiSehat.Care.Tests`) | 462 | 462 | 0 | `dotnet test`, 30 Dec 2026 (26 new for the 7-day adherence view, CA-183 to CA-203; 31 new for data cleanup, CA-172 to CA-182; the earlier hand-counted baseline of 404 was one too low, the measured baseline was 405) |
| Prescription (`tests/DawaiSehat.Prescription.Tests`) | 291 (183 fast, 108 Integration) | 291 | 0 | `dotnet test`, 22 Dec 2026 |
| Dashboard unit tests (`web/`) | 117 | 117 | 0 | `npm test`, 30 Dec 2026 (11 files; WEB-111 to WEB-120 are the "Last 7 days" section; WEB-109 and WEB-110 are the 429 message); 64 of them are new for the Prescriptions screen (WEB-50 to WEB-108) |
| End to end (Playwright) | 7 plan rows (E2E-01, 02, 04, 05, 06, 07 in one spec, plus E2E-08 by script) | all passing | 0 | Run of 12 Dec 2026, about 4.7 minutes. Taken from the test plan; **not re-run for this report** |

Notes:

- Counts are test methods as the runner counts them (a test with several inputs counts once per input).
- E2E-08 is a manual run of `web/e2e/send-reply.mjs`, not an automated test.
- The Prescriptions screen is covered by unit tests with a mocked api module only. It was not clicked through with a real Prescription service or a browser, and there is no Playwright test for it (E2E-03 stays Planned). RX-07 is only partly covered (WEB-71, WEB-76).
- Rows still **Planned** in the plan: E2E-03 (prescription), SF-01 to SF-06 (E2E and prompt-injection versions), RX-01 to RX-09 (Prescription features; the skeleton rows PX-* are passing), DS-01 to DS-05, DS-09, WH-09, WH-10, RP-09, CA-10, EV-01 to EV-06. Several of these are covered by other rows (for example DS-04 by RM-49, and SF-05 partly by RM-39); the plan has not been cleaned up.

## 5. Safety rules and the tests that cover them

The rules are from section 8 of `docs/architecture.md`. Only tests that exist are listed.

| Safety rule | Test IDs | Gap |
|---|---|---|
| Unwell reply: fixed, non-AI message, always sent | RP-04, RP-05, RP-13, RP-16, RP-18 (parser: unwell wins, 35 phrases); RM-38 (sent with no dose, inactive patient, failing update, failing first send, both sends failing); RM-41 (also when opted out); RM-66 (timeout) | The unwell word list needs review by a native speaker |
| Unwell: caregiver is alerted | RM-62 to RM-65, RM-67 (event written, also when the safety send or outbox fails); CA-65 (alert and template); CA-95 (unknown patient logged as Error); E2E-06 (browser, whole flow) | A crash between the safety send and the outbox write loses the alert (RM-71, accepted) |
| A caregiver alert is never silently lost | CA-69, CA-87 to CA-90, CA-96 (save first, retry up to 5 times in 24 hours, no double send), CA-97, CA-130 (status failure never blocks the alert), RM-58 (outbox keeps failed rows) | A stale WhatsApp token is not detected at start |
| If unsure, ask a plain yes/no question | RP-06, RP-07, RP-15 (contradictions are not guessed), RM-37 | None |
| STOP ends reminders | RM-39, RM-40 (STOP inside a sentence is not STOP), RM-135, RM-136 (Urdu and Roman STOP words, spelling variants, a bare "band" is not a STOP), RM-137 to RM-143, RM-147 (START restarts reminders, only by the patient, no second welcome, no catch-up), RM-28 and RM-52 (opted-out or inactive patients are not reminded or escalated), RM-41 | The STOP and START word lists need review by a native speaker; a bare "band" is deliberately not a STOP word; the caregiver is not told about an opt-out (no Care-side flag yet). The full E2E version (SF-05) and the caregiver notice are not built |
| A caregiver sees only their own data | CA-09, CA-44 (patients and medicines: 404, same body as missing), CA-76, CA-79, CA-81 (alerts, no phone numbers), CA-114 (today view) | RAG, agent and MCP checks do not exist yet |
| Login security | CA-02, CA-15, CA-16 (no user enumeration), CA-18 (lockout), CA-19, CA-22, CA-24 (algorithm and audience), CA-35 | Rate limiting per IP is built (CA-148 to CA-168); counters are per process (one Care instance) |
| Webhook is authentic | SG-01 to SG-07, WH-05, WH-12, WH-13 (fails closed without secret), WH-16, WH-18, WA-06 | None |
| No private data in logs | WA-14 to WA-16, WA-18, WA-19, RM-11, RM-15, RM-29, RM-46, RM-55, RM-60, CA-61, CA-67, CA-70 | The plan's SF-04 (mask numbers like `+92300*****01`) is Planned: the code does not mask, it never logs numbers at all |
| A catalog match is a suggestion; read text is never changed; a different strength is flagged and capped at 0.5 | PX-164 to PX-166, PX-179, PX-186 to PX-194 | The caregiver screen does not exist yet (the confirm step records the decision per item, PX-199 to PX-213) |
| The AI may only choose among retrieved catalog rows | PX-173, PX-181 | Prompt injection on a real photo (SF-03) Planned |
| Message text is data, not an instruction | RP-10 (instruction-like text gives UNKNOWN) | SF-02 and SF-03 (E2E and prescription) Planned |
| Duplicate deliveries do nothing twice | WH-08, WH-15, DB-04, RM-03, RM-16, RM-34, RM-35, RM-50, RM-73, CA-66, CA-123 | None |
| Outbox: change and event together | CA-31, CA-55, CA-57, CA-63, RM-57 to RM-61, RM-112, RM-113, CA-169, CA-170 | Kafka itself is faked in these tests |
| Times in UTC, shown in Asia/Karachi | DB-06, DS-06, RM-20 to RM-23, CA-42, CA-105, CA-116, WEB-14 | None |
| Runs without secrets and without Meta | WA-01, WA-02, WA-07, CA-83 to CA-85, CA-17, WA-20 (manual send endpoints hidden in production) | None |
| A medicine is active only after the caregiver confirms (prescription draft) | The confirm step only records item statuses and the confirmation (PX-199 to PX-213); it creates no medicine, so a draft is never active. Adding the medicine to Care is the dashboard screen, not built | RX-07 and E2E-03 Planned |

## 6. Known flaky tests

| Test | What happened | What was done |
|---|---|---|
| RM-49 `ReminderSchedulerTests.Missed_AfterTheSecondTimer_SetsStatusAndWritesExactlyOneDoseMissedRow` | Failed once in a run where the Care and Reminder suites ran in parallel on one machine. It passed alone and in the next runs | Not reproduced, no cause found. The failure message includes the scheduler log, so the next failure will show more. It passed in the full run of 12 Dec 2026 |
| `ReplyFlowTests.OldSentAt_WithANewerPendingDose_ChangesNothingAndSendsNothing("mausam acha hai")` | Failed once in a full run where the Reminder and Care suites ran in parallel (PR #19). The failure message was not captured and it was not reproduced in 4 more runs of the class. The likely cause is a transient database error (HTTP 500) under load. The test helper now prints the status, body and app log on failure | Not reproduced since. If it comes back, keep the printed output and add the cause here |
| `ReminderSchedulerTests.Welcomes_AreCappedPerTick`, `EmbeddingModelTests.Seed_RowsWithEmbeddingButNoModel_AreEmbeddedAgain`, `CatalogSeederTests.TrigramSearch_MisspelledName_FindsTheRow` | Failed once in a full run of all three suites in parallel (22 Dec 2026, package update): the whole run took 9 to 12 minutes instead of about 5, so the machine was overloaded. All three pass alone | Not reproduced; watch in CI. Same family as the rows above: timing under load |
| `ReplyFlowTests.Later_ThenTaken_StillClosesTheDose` | Failed once in a full Reminder run on 30 Dec 2026 (run took 5 min 35 s); the failure message was not captured. It passed alone 3 times and in two other full runs (553 and 559 tests) | Not reproduced, no cause found. Treated as load-related; investigate if it fails again |
| Care startup test (fixed, PR #10) | The test thread could read a disposed service provider because the JWT settings were checked too late | Fixed: the settings are now checked during `Build()` |

Both open cases touch Docker and timing, so a machine under load is the first suspect. Treat a single failure that passes on re-run as a signal to investigate, not to ignore.

## 7. What is not tested

- **Data cleanup (retention).** Not tested: a delete that fails halfway through a run (each batch is its own statement, so the effect is only that the next run continues), and a run cancelled while the app stops. Alerts are deleted by age only, seen or not and sent or not (CA-172 shows it). The EF snapshot `ProductVersion` change from 10.0.13 to 10.0.16 in the two migration snapshots is tooling noise, not a model change.
- **Real Meta.** No automated test sends a real WhatsApp message or receives a real webhook. Request shapes are tested against fake HTTP handlers. One manual real-Meta run was done on 14 Dec 2026 with the project owner's own WhatsApp number: the approved `dose_reminder` template (first and second reminder), then `caregiver_missed_dose` after the dose became Missed, then `caregiver_unwell_alert` after a simulated unwell reply. Meta accepted every send and the owner confirmed on the phone that all messages arrived. Not covered by that run: real webhooks coming from Meta (the reply was a signed test request), voice messages, and the free-text safety message (Meta delivers it only inside the 24-hour window).
- **A real phone.** No test on a real device. The Roman Urdu texts (`ReplyTexts.cs`) are marked for the owner to review and were not tried with a real elderly user.
- **Voice notes.** Voice messages are only stored (WH-14, RM-44). Understanding them is not built.
- **Load and performance.** No load test. The scheduler handles patients one after another, and the hand-off notes say so.
- **Several instances.** Two schedulers (with a fake lock) and two outbox publishers on one real database are tested (RM-107, RM-112, RM-113, CA-169, CA-170), and the Redis lock alone against a real Redis (RM-108 to RM-110). The Redis lock expiring mid-tick is tested with a fake lock (RM-118: a duplicate message is the known limit). Not tested: two real Reminder processes with a real Redis and a real Redis outage under load; the rate limiter counters stay per process.
- **Real Kafka in .NET tests.** The broker is faked. Only the end-to-end run uses a real one.
- **Security scanning.** No penetration test, dependency scan or static analysis tool beyond the code reviews done for each pull request.
- **Browsers other than Chromium** and real phones for the dashboard (the layout was checked at 390x844 in Chromium).
- **Deployed environment.** Nothing was tested in the cloud. Deployment is done by the owner.
- **Real AI quality.** Two small evaluations on SYNTHETIC names made up by Claude. PX-185 covers the retriever (fake letter-trigram embeddings) and the spelling-only matcher ONLY, and checks the brand only, not strength, form or confidence: 22 of 22 correct brands, on an easy set (mostly one or two wrong letters). Only 2 of those 22 correct matches score 0.7 or higher, so without Gemini nearly every match is shown as low confidence. PX-198 (10 names that are not in the catalog, several lookalikes, through the upload with safety rules): 10 of 10 not presented confidently (2 no match, 8 low confidence). Read it with the previous number: that is mostly because the spelling matcher is rarely confident, not because it recognises unknown names. None of this measures the Gemini matcher, real Gemini embeddings, real handwriting or real accuracy. The `tests/eval/` sets of the plan do not exist.

## 8. Defects found by review and end-to-end runs, and fixed

Only fixes that the git history or the test plan names as review or end-to-end findings are listed. Review findings inside the larger feature pull requests (#19, #20, #23) were fixed before merge and are not separate commits, so they are not listed here.

| Found by | Defect | Fixed in |
|---|---|---|
| Review | Reply parser: safety gaps (commit `6805220`, "fix safety gaps found in review"). Examples in the plan: unwell words inside a "taken" reply (RP-16), negation spellings (RP-14), contradictions (RP-15) | PR #4 |
| Review | Webhook: start-up check for secrets, Meta timestamps, body size limit tests (commit `2637491`) | PR #6 |
| Review | Database: `--migrate` could start the server, UTC conversion, unpinned image (commit `330a950`) | PR #5 |
| Flaky test | Care startup test could read a disposed service provider, because the JWT settings were checked too late | PR #10 |
| End-to-end run | On a fresh Kafka the first medicine reached Reminder 3.5 minutes late (default topic refresh is 5 minutes). Both consumers now refresh every 5 seconds | PR #24 (RM-80, CA-131) |
| End-to-end run | An Unwell alert showed "Medicines not listed" | PR #24 (WEB-31) |
| End-to-end run | "Log out" broke into two lines on a phone screen | PR #24 (E2E-07) |
| Own test run | Prescription upload without a reader answered 415 instead of 503: an unregistered interface parameter was read from the request body. Fixed with `[FromServices]` (PX-144) | P3 (this branch) |
