// Shapes of the Care API answers (see src/DawaiSehat.Care/Features/*).

export type Instructions = "before_food" | "after_food" | "any_time";

export interface Patient {
  id: string;
  name: string;
  whatsappNumber: string;
  language: "ur" | "en";
  timeZone: string;
  isActive: boolean;
  createdAt: string;
}

export interface NewPatient {
  name: string;
  whatsappNumber: string;
  language: "ur" | "en";
  timeZone?: string;
}

export interface Schedule {
  time: string; // "HH:mm", the patient's local time
  daysOfWeek: number[]; // 1 = Monday ... 7 = Sunday
}

export interface Medication {
  id: string;
  name: string;
  strength: string | null;
  doseQuantity: number;
  instructions: Instructions;
  startDate: string;
  endDate: string | null;
  createdAt: string;
  schedules: Schedule[];
}

export interface NewMedication {
  name: string;
  strength?: string;
  doseQuantity: number;
  instructions: Instructions;
  times: string[];
  startDate?: string;
  endDate?: string;
  daysOfWeek?: number[];
}

export interface Alert {
  id: string;
  patientId: string;
  patientName: string;
  type: "Missed" | "Unwell";
  doseId: string | null;
  scheduledAt: string | null;
  medicines: string | null;
  createdAt: string;
  seenAt: string | null;
  whatsappSent: boolean;
}

export interface LoginResult {
  accessToken: string;
  expiresAt: string;
}

export interface Signup {
  name: string;
  email: string;
  password: string;
  whatsappNumber: string;
}

// NoRecord = the dose time is long past and Care never learned an outcome (not the same as Missed).
export type DoseStatus = "Taken" | "Missed" | "Waiting" | "Upcoming" | "NoRecord";

export interface TodayDose {
  scheduledAt: string; // UTC moment of the dose
  localTime: string; // "HH:mm" in the patient's time zone
  medicines: string;
  status: DoseStatus;
}

export interface TodayPatient {
  patientId: string;
  patientName: string;
  doses: TodayDose[];
}

// Edit a patient: the WhatsApp number cannot be changed, so it is not part of this shape.
export interface UpdatePatient {
  name: string;
  language: "ur" | "en";
  timeZone?: string;
}
