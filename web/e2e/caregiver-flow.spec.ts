// One long click-through of the whole product, written as readable steps. It doubles as the demo script
// (docs/demo-script.md): `npm run e2e` runs it fast, `npm run e2e:demo` records the video.
//
// It needs a stack that is ALREADY running, started with short demo timers (docs/run-locally.md):
//   Care on API_URL (default http://localhost:5070), Reminder on REMINDER_URL, dashboard on WEB_URL (default 5173),
//   and the same WhatsApp__AppSecret in Reminder as TEST_APP_SECRET here. WhatsApp must be the fake one.
import { expect, test, type Locator, type Page } from "@playwright/test";
import { mkdirSync } from "node:fs";
import { sendReply } from "./send-reply.mjs";

const reminderUrl = requiredEnv("REMINDER_URL");
const appSecret = requiredEnv("TEST_APP_SECRET");

// Placeholders only, never real numbers. The patient number must be unique in the database, so the last 7 digits are random.
const caregiverNumber = "920000000001";
const patientNumber = process.env.PATIENT_NUMBER ?? `92000${String(Math.floor(Math.random() * 1e7)).padStart(7, "0")}`;
const runId = Date.now();
const email = `e2e-${runId}@example.test`;
const password = "Demo-pass-1234";
const patientName = `Ammi ${runId % 10000}`;
const screenshotDir = "e2e-output/screenshots";

function requiredEnv(name: string): string {
  const value = process.env[name];
  if (!value) throw new Error(`Set the environment variable ${name} (see docs/run-locally.md).`);
  return value;
}

/** "HH:mm" in Karachi (UTC+5, no daylight saving), N whole minutes after the start of the current minute. Computed from UTC on purpose: the TZ of this computer does not matter. */
function karachiTimeInMinutes(minutes: number): string {
  const startOfMinute = Math.floor(Date.now() / 60_000) * 60_000;
  const karachi = new Date(startOfMinute + (5 * 60 + minutes) * 60_000);
  return `${String(karachi.getUTCHours()).padStart(2, "0")}:${String(karachi.getUTCMinutes()).padStart(2, "0")}`;
}

/** In the demo run the element gets an orange frame for a moment, so the viewer sees what is meant. */
async function spotlight(locator: Locator): Promise<void> {
  if (!test.info().config.metadata.demo) return;
  await locator.evaluate((element) => {
    (element as HTMLElement).style.outline = "3px solid #ff6f00";
    (element as HTMLElement).style.outlineOffset = "2px";
  });
  await locator.page().waitForTimeout(900);
}

async function openScreen(page: Page, name: "Today" | "Patients" | "Alerts") {
  await page.getByRole("button", { name, exact: true }).click();
  await expect(page.getByRole("heading", { name, level: 2 })).toBeVisible();
}

function doseRow(page: Page, localTime: string): Locator {
  return page.getByRole("listitem").filter({ hasText: localTime });
}

/** Keeps pressing "Refresh now" on the Today screen until the dose shows the wanted status. */
async function waitForDoseStatus(page: Page, localTime: string, status: string, timeoutMs: number) {
  await expect(async () => {
    await page.getByRole("button", { name: "Refresh now" }).click();
    await expect(doseRow(page, localTime).getByText(status, { exact: true })).toBeVisible({ timeout: 2_000 });
  }).toPass({ timeout: timeoutMs, intervals: [3_000] });
}

/** Opens the Alerts screen again until an alert with this title and the patient name is listed. */
async function waitForAlert(page: Page, title: string, timeoutMs: number): Promise<Locator> {
  const alert = page.getByRole("listitem").filter({ hasText: patientName }).filter({ hasText: title });
  await expect(async () => {
    await openScreen(page, "Today");
    await openScreen(page, "Alerts");
    await expect(alert).toBeVisible({ timeout: 2_000 });
  }).toPass({ timeout: timeoutMs, intervals: [3_000] });
  return alert;
}

async function expectNoSideScroll(page: Page) {
  const overflow = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
  expect(overflow, "page is wider than the screen").toBeLessThanOrEqual(0);
}

async function expectInsideScreen(page: Page, locator: Locator) {
  await expect(locator).toBeVisible();
  const box = await locator.boundingBox();
  const width = page.viewportSize()!.width;
  expect(box, "no box").not.toBeNull();
  expect(box!.x).toBeGreaterThanOrEqual(0);
  expect(box!.x + box!.width).toBeLessThanOrEqual(width);
}

test("caregiver: signup to missed-dose alert, with fake WhatsApp", async ({ page }) => {
  mkdirSync(screenshotDir, { recursive: true });
  const time1 = karachiTimeInMinutes(2);
  const time2 = karachiTimeInMinutes(3);
  if (time2 < time1) throw new Error("Too close to midnight in Karachi: run the test again in a few minutes.");

  await test.step("Sign up as a new caregiver", async () => {
    await page.goto("/");
    await page.getByRole("button", { name: "Create an account" }).click();
    await page.getByLabel("Your name").fill("Demo Caregiver");
    await page.getByLabel("Email").fill(email);
    await page.getByLabel("Password").fill(password);
    await page.getByLabel("Your WhatsApp number").fill(caregiverNumber);
    await spotlight(page.getByRole("button", { name: "Sign up" }));
    await page.getByRole("button", { name: "Sign up" }).click();
    await expect(page.getByRole("heading", { name: "Today", level: 2 })).toBeVisible();
  });

  await test.step("Log out works, a wrong password shows an error, the right one logs in", async () => {
    const logout = page.getByRole("button", { name: "Log out" });
    await spotlight(logout);
    await logout.click();
    await expect(page.getByRole("heading", { name: "Log in" })).toBeVisible();

    await page.getByLabel("Email").fill(email);
    await page.getByLabel("Password").fill("Wrong-password-1");
    await page.getByRole("button", { name: "Log in" }).click();
    await expect(page.getByRole("alert")).toBeVisible();
    await spotlight(page.getByRole("alert"));

    await page.getByLabel("Password").fill(password);
    await page.getByRole("button", { name: "Log in" }).click();
    await expect(page.getByRole("heading", { name: "Today", level: 2 })).toBeVisible();
  });

  await test.step("Add a patient: a bad number is refused, a good one is saved", async () => {
    await openScreen(page, "Patients");
    await page.getByLabel("Patient name").fill(patientName);
    await page.getByLabel("Patient WhatsApp number").fill("12345");
    await page.getByRole("button", { name: "Add patient" }).click();
    await expect(page.getByRole("alert")).toContainText(/whatsapp/i);
    await spotlight(page.getByRole("alert"));

    await page.getByLabel("Patient WhatsApp number").fill(patientNumber);
    await page.getByRole("button", { name: "Add patient" }).click();
    await expect(page.getByRole("button", { name: patientName })).toBeVisible();
  });

  await test.step(`Add two medicines at ${time1} and ${time2} (Karachi time)`, async () => {
    await page.getByRole("button", { name: patientName }).click();
    await expect(page.getByRole("heading", { name: patientName })).toBeVisible();

    for (const [name, time] of [["Panadol", time1], ["Disprin", time2]]) {
      await page.getByLabel("Medicine name").fill(name);
      await page.getByLabel("Time 1").fill(time);
      await page.getByRole("button", { name: "Add medicine" }).click();
      await expect(page.getByText(name, { exact: false }).first()).toBeVisible();
    }
    await spotlight(page.getByRole("heading", { name: "Medicines" }));
  });

  await test.step("Today shows both doses as Upcoming", async () => {
    await openScreen(page, "Today");
    for (const time of [time1, time2]) {
      await expect(doseRow(page, time).getByText("Upcoming", { exact: true })).toBeVisible();
    }
    await spotlight(page.getByRole("heading", { name: patientName }));
  });

  await test.step(`Wait until ${time1}; the first dose is due`, async () => {
    await waitForDoseStatus(page, time1, "Waiting", 4 * 60_000);
  });

  await test.step('The patient answers "le li": dose 1 becomes Taken', async () => {
    // The scheduler creates the dose row at its next tick. A reply that comes earlier finds no dose and changes nothing,
    // so the reply is repeated (new message id each time) until Today shows Taken.
    await expect(async () => {
      const status = await sendReply({ reminderUrl, appSecret, number: patientNumber, text: "le li" });
      expect(status, "webhook status (401 = TEST_APP_SECRET is not the Reminder's WhatsApp__AppSecret)").toBe(200);
      await page.getByRole("button", { name: "Refresh now" }).click();
      await expect(doseRow(page, time1).getByText("Taken", { exact: true })).toBeVisible({ timeout: 4_000 });
    }).toPass({ timeout: 90_000, intervals: [8_000] });
    await spotlight(doseRow(page, time1));
  });

  await test.step("Dose 2 gets no answer: second reminder, then Missed", async () => {
    await waitForDoseStatus(page, time2, "Missed", 6 * 60_000);
    await spotlight(doseRow(page, time2));
  });

  await test.step("Alerts shows the Missed alert, WhatsApp to the caregiver was sent", async () => {
    const alert = await waitForAlert(page, "Missed dose", 60_000);
    await expect(alert).toContainText("Disprin");
    await expect(alert).toContainText("WhatsApp message to you: sent");
    await spotlight(alert);
  });

  await test.step("Mark seen; the unseen filter is empty", async () => {
    const alert = page.getByRole("listitem").filter({ hasText: "Missed dose" });
    await alert.getByRole("button", { name: "Mark seen" }).click();
    await expect(alert.getByRole("button", { name: "Mark seen" })).toHaveCount(0);

    await page.getByLabel("Show unseen only").check();
    await expect(page.getByText("No alerts.")).toBeVisible();
  });

  await test.step('The patient writes "seene mein dard": an Unwell alert appears', async () => {
    const status = await sendReply({ reminderUrl, appSecret, number: patientNumber, text: "seene mein dard" });
    expect(status).toBe(200);
    const alert = await waitForAlert(page, "unwell", 90_000);
    await expect(alert).toContainText("WhatsApp message to you:");
    await spotlight(alert);
  });

  await test.step("Layout: Today and Alerts on a desktop and on a phone", async () => {
    await page.getByLabel("Show unseen only").uncheck().catch(() => undefined);
    for (const [label, size] of [["desktop", { width: 1280, height: 800 }], ["phone", { width: 390, height: 844 }]] as const) {
      await page.setViewportSize(size);
      for (const screen of ["Today", "Alerts"] as const) {
        await openScreen(page, screen);
        await expect(page.getByRole("listitem").first()).toBeVisible();
        await expectNoSideScroll(page);
        for (const name of ["Today", "Patients", "Alerts", "Log out"]) {
          await expectInsideScreen(page, page.getByRole("button", { name, exact: true }));
        }
        await page.screenshot({ path: `${screenshotDir}/${screen.toLowerCase()}-${label}.png`, fullPage: true });
      }
    }
    await page.setViewportSize({ width: 1280, height: 800 });
  });

  await test.step("Edit the patient, archive, show archived, restore", async () => {
    const newName = `${patientName} B`;
    await openScreen(page, "Patients");
    await page.getByRole("button", { name: patientName }).click();
    await page.getByRole("button", { name: "Edit", exact: true }).click();
    await page.getByLabel("Patient name").fill(newName);
    await page.getByRole("button", { name: "Save" }).click();
    await expect(page.getByRole("heading", { name: newName })).toBeVisible();

    page.once("dialog", (dialog) => dialog.accept());
    await page.getByRole("button", { name: "Archive" }).click();
    await expect(page.getByText("Archived", { exact: true })).toBeVisible();

    await openScreen(page, "Patients");
    await expect(page.getByRole("button", { name: newName, exact: true })).toHaveCount(0);
    await page.getByLabel("Show archived").check();
    await expect(page.getByRole("button", { name: newName, exact: true })).toBeVisible();
    await page.getByRole("button", { name: `Restore ${newName}` }).click();
    await expect(page.getByRole("button", { name: `Restore ${newName}` })).toHaveCount(0);
  });

  await test.step("Log out", async () => {
    await page.getByRole("button", { name: "Log out" }).click();
    await expect(page.getByRole("heading", { name: "Log in" })).toBeVisible();
    expect(await page.evaluate(() => sessionStorage.getItem("dawai.token"))).toBeNull();
  });
});
