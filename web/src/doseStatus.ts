import type { DoseStatus } from "./types";

// The status is always written as text, not only shown as a colour (colour alone is hard to see for some people).
export const statusClass: Record<DoseStatus, string> = {
  Taken: "badge badge-taken",
  Missed: "badge badge-missed",
  Waiting: "badge badge-waiting",
  Upcoming: "badge badge-upcoming",
  NoRecord: "badge badge-norecord",
};

// The words shown to the caregiver ("NoRecord" is the name in the API).
export const statusText: Record<DoseStatus, string> = {
  Taken: "Taken",
  Missed: "Missed",
  Waiting: "Waiting",
  Upcoming: "Upcoming",
  NoRecord: "No record",
};
