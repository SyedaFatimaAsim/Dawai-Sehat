// Sends a fake WhatsApp reply to the Reminder webhook, signed like Meta signs it.
// Used by the e2e test and by hand (see docs/run-locally.md):
//   REMINDER_URL=http://localhost:5069 TEST_APP_SECRET=<same as WhatsApp__AppSecret> \
//     node e2e/send-reply.mjs 920000000002 "le li"
import { createHmac, randomUUID } from "node:crypto";
import { fileURLToPath } from "node:url";

/** The JSON Meta posts for one text message (same shape as tests/DawaiSehat.Reminder.Tests/Webhook/MetaPayloads.cs). */
export function buildPayload({ from, text, messageId }) {
  return JSON.stringify({
    object: "whatsapp_business_account",
    entry: [
      {
        id: "WABA-ID",
        changes: [
          {
            field: "messages",
            value: {
              messaging_product: "whatsapp",
              messages: [
                {
                  from,
                  id: messageId,
                  timestamp: String(Math.floor(Date.now() / 1000)),
                  type: "text",
                  text: { body: text },
                },
              ],
            },
          },
        ],
      },
    ],
  });
}

/** "sha256=" + HMAC-SHA256(raw body, app secret), the value of the X-Hub-Signature-256 header. */
export function sign(body, appSecret) {
  return "sha256=" + createHmac("sha256", appSecret).update(body, "utf8").digest("hex");
}

/** Posts a signed text message to {reminderUrl}/webhook. Returns the HTTP status (200 = accepted). */
export async function sendReply({ reminderUrl, appSecret, number, text }) {
  const body = buildPayload({ from: number, text, messageId: `wamid.DEMO-${randomUUID()}` });
  const response = await fetch(`${reminderUrl.replace(/\/+$/, "")}/webhook`, {
    method: "POST",
    headers: { "Content-Type": "application/json", "X-Hub-Signature-256": sign(body, appSecret) },
    body,
  });
  return response.status;
}

// Command line use: node send-reply.mjs <number> <text>
if (process.argv[1] === fileURLToPath(import.meta.url)) {
  const [number, text] = process.argv.slice(2);
  const reminderUrl = process.env.REMINDER_URL;
  const appSecret = process.env.TEST_APP_SECRET;
  if (!number || !text || !reminderUrl || !appSecret) {
    console.error('Usage: REMINDER_URL=... TEST_APP_SECRET=... node e2e/send-reply.mjs <number> "<text>"');
    process.exit(2);
  }
  const status = await sendReply({ reminderUrl, appSecret, number, text });
  console.log(`Webhook answered ${status} (200 = accepted, 401 = wrong secret).`);
  process.exit(status === 200 ? 0 : 1);
}
