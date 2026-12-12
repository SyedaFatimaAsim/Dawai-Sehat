// All times are shown in Pakistan time, whatever the time zone of the browser.
const karachi = new Intl.DateTimeFormat("en-GB", {
  timeZone: "Asia/Karachi",
  dateStyle: "medium",
  timeStyle: "short",
});

export function formatKarachi(iso: string): string {
  return `${karachi.format(new Date(iso))} (PKT)`;
}
