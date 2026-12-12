# Demo video script

The video is recorded by the Playwright test (`npm run e2e:demo`, see `docs/run-locally.md`). The browser moves by itself, slowly, and important things get an orange frame. There is no sound: Fatima narrates it afterwards. Each scene below matches one `test.step` in `web/e2e/caregiver-flow.spec.ts`. The whole video is about 8 to 10 minutes because of the dose timers (cut the waiting parts when you edit).

Scene order, with what to say:

1. **Sign up.** "A caregiver, for example a daughter, creates an account with her name, email, password and her own WhatsApp number. Alerts will go to this number."
2. **Log out, wrong password, log in.** "Log out is always visible. A wrong password shows a clear error and does not log in. The right password opens the app."
3. **Add a patient.** "She adds her mother. A wrong number is refused with a clear message. A good number (92 and 10 digits) is saved."
4. **Add two medicines.** "She adds Panadol and Disprin with times a few minutes from now. Times are the patient's local time in Karachi."
5. **Today: both doses Upcoming.** "The Today screen shows each dose of the day with a status word. Both are Upcoming. The status is a word, not only a colour."
6. **The first dose is due.** "At the dose time the Reminder service sends the WhatsApp reminder to the patient (here a fake sender, no real message). Today moves the dose to Waiting."
7. **The patient replies "le li".** "The patient answers in Roman Urdu. The system understands it and marks the dose Taken. The caregiver sees Taken on Today."
8. **The second dose gets no answer.** "She does not answer. The system sends a second reminder after a while. With no answer again, the dose becomes Missed. (The real timers are 30 and 30 minutes, here 1 and 1.)"
9. **Alerts: Missed dose.** "The caregiver gets an alert on the Alerts screen, and a WhatsApp message to her own number. The screen says that the WhatsApp message was sent."
10. **Mark seen.** "She marks the alert as seen. With 'Show unseen only' the list is empty now."
11. **The patient writes "seene mein dard".** "The patient writes that she has chest pain. The patient gets a fixed safety message, and the caregiver gets an Unwell alert at once. The system gives no medical advice."
12. **Phone and desktop layout.** "The screens work on a big screen and on a phone, without sideways scrolling, and all buttons can be reached."
13. **Log out.** "Done: the token is removed and the login screen is shown."

## Where is the video

- The recording is written by Playwright to `web/e2e-output/video/<test folder>/video.webm` (1280x800, WebM).
- The final copy of this run: see the report of the task (path and size), normally `web/e2e-output/video/demo.webm`.
- **The video is not committed** (the folder is ignored by git). Copy it to a place you like, for example your portfolio folder, and edit out the waiting parts.
- Screenshots of Today and Alerts (desktop and phone) are in `web/e2e-output/screenshots/`.
