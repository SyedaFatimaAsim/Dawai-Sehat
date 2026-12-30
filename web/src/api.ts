import type {
  Adherence,
  Alert,
  LoginResult,
  Medication,
  NewMedication,
  NewPatient,
  Patient,
  PrescriptionDetail,
  PrescriptionSummary,
  Signup,
  TodayPatient,
  UpdatePatient,
} from "./types";

// The one place that talks to the Care service.
// Local default = Care started with `dotnet run`. In a production build the address must be set: a build that
// silently points at localhost would only fail on the caregiver's phone.
const configuredUrl: string = import.meta.env.VITE_CARE_API_URL || "";
if (import.meta.env.PROD && configuredUrl === "") {
  throw new Error("VITE_CARE_API_URL is not set. Set it when you run `npm run build` (see docs/deployment-handoff.md).");
}
const baseUrl = (configuredUrl || "http://localhost:5070").replace(/\/+$/, "");

/**
 * The address of the Prescription service, or null when the Prescriptions screen must stay hidden.
 * Unlike Care, a missing address in a production build is NOT an error: dashboards that were built before this
 * screen existed keep working, they simply have no "Prescriptions" menu item.
 */
export function resolvePrescriptionBaseUrl(configured: string | undefined, isProduction: boolean): string | null {
  const value = (configured ?? "").trim();
  if (value === "") return isProduction ? null : "http://localhost:5071";
  return value.replace(/\/+$/, "");
}

const prescriptionBaseUrl = resolvePrescriptionBaseUrl(import.meta.env.VITE_PRESCRIPTION_API_URL, import.meta.env.PROD);

/** True when this build knows where the Prescription service is. The menu item is shown only then. */
export const prescriptionsEnabled: boolean = prescriptionBaseUrl !== null;

const TOKEN_KEY = "dawai.token";

// The token lives in memory and in sessionStorage (gone when the tab closes), never in localStorage.
let token: string | null = sessionStorage.getItem(TOKEN_KEY);
let unauthorizedHandler: (() => void) | null = null;

export function setToken(value: string): void {
  token = value;
  sessionStorage.setItem(TOKEN_KEY, value);
}

export function clearToken(): void {
  token = null;
  sessionStorage.removeItem(TOKEN_KEY);
}

export function hasToken(): boolean {
  return token !== null;
}

/** The app registers one function that shows the login screen. It runs when the server says 401 for a request with a token. */
export function onUnauthorized(handler: (() => void) | null): void {
  unauthorizedHandler = handler;
}

/** "Too many attempts. Please wait about 5 minutes and try again." The wait comes from the Retry-After header (seconds). */
export function tooManyRequestsMessage(retryAfter: string | null): string {
  const seconds = retryAfter !== null && /^\d+$/.test(retryAfter.trim()) ? Number(retryAfter.trim()) : 0;
  let wait = "a moment";
  if (seconds >= 3600) {
    const hours = Math.ceil(seconds / 3600);
    wait = `about ${hours} ${hours === 1 ? "hour" : "hours"}`;
  } else if (seconds >= 60) {
    const minutes = Math.ceil(seconds / 60);
    wait = `about ${minutes} ${minutes === 1 ? "minute" : "minutes"}`;
  }
  return `Too many attempts. Please wait ${wait} and try again.`;
}

/** An error answer from Care. fieldErrors comes from a 400 validation answer: { field: [messages] }. */
export class ApiError extends Error {
  status: number;
  fieldErrors: Record<string, string[]>;

  constructor(status: number, message: string, fieldErrors: Record<string, string[]> = {}) {
    super(message);
    this.status = status;
    this.fieldErrors = fieldErrors;
  }
}

// One helper for both services: it adds the token, turns a failed call into an ApiError and handles 401.
// body is JSON, or FormData for an upload (the browser then sets the multipart Content-Type itself).
async function send(base: string, method: string, path: string, body?: unknown): Promise<Response> {
  const headers: Record<string, string> = {};
  const isForm = body instanceof FormData;
  if (body !== undefined && !isForm) headers["Content-Type"] = "application/json";
  const sentToken = token;
  if (sentToken) headers["Authorization"] = `Bearer ${sentToken}`;

  let response: Response;
  try {
    response = await fetch(`${base}${path}`, {
      method,
      headers,
      body: body === undefined ? undefined : isForm ? body : JSON.stringify(body),
    });
  } catch {
    throw new ApiError(0, "Cannot reach the server. Check your connection and try again.");
  }

  if (response.ok) return response;

  // 401 with a token = the token is expired or invalid: forget it and go back to login.
  // 401 without a token is just a wrong password at login, so the screen shows the message.
  if (response.status === 401 && sentToken) {
    clearToken();
    unauthorizedHandler?.();
  }
  throw await toApiError(response);
}

async function readJson<T>(response: Response): Promise<T> {
  if (response.status === 204) return undefined as T;
  return (await response.json()) as T;
}

async function request<T>(method: string, path: string, body?: unknown): Promise<T> {
  return readJson<T>(await send(baseUrl, method, path, body));
}

function prescriptionBase(): string {
  if (prescriptionBaseUrl === null) throw new ApiError(0, "The Prescription service is not set up in this build.");
  return prescriptionBaseUrl;
}

async function prescriptionRequest<T>(method: string, path: string, body?: unknown): Promise<T> {
  return readJson<T>(await send(prescriptionBase(), method, path, body));
}

async function toApiError(response: Response): Promise<ApiError> {
  let data: { error?: string; title?: string; errors?: Record<string, string[]> } = {};
  try {
    data = await response.json();
  } catch {
    // The answer had no JSON body; use the generic message below.
  }
  // 429 from the rate limiter (Care) or the upload cap: one clear text for every screen, whatever the server wrote.
  const message =
    response.status === 429
      ? tooManyRequestsMessage(response.headers.get("Retry-After"))
      : (data.error ?? data.title ?? `Request failed (${response.status}).`);
  return new ApiError(response.status, message, data.errors ?? {});
}

export const api = {
  signup: (body: Signup) => request<{ id: string }>("POST", "/auth/signup", body),
  login: (email: string, password: string) => request<LoginResult>("POST", "/auth/login", { email, password }),

  listPatients: (includeArchived = false) =>
    request<Patient[]>("GET", includeArchived ? "/patients?includeArchived=true" : "/patients"),
  getPatient: (id: string) => request<Patient>("GET", `/patients/${id}`),
  createPatient: (body: NewPatient) => request<{ id: string }>("POST", "/patients", body),
  updatePatient: (id: string, body: UpdatePatient) => request<Patient>("PUT", `/patients/${id}`, body),
  archivePatient: (id: string) => request<Patient>("POST", `/patients/${id}/archive`),
  restorePatient: (id: string) => request<Patient>("POST", `/patients/${id}/restore`),

  listMedications: (patientId: string) => request<Medication[]>("GET", `/patients/${patientId}/medications`),
  createMedication: (patientId: string, body: NewMedication) =>
    request<{ id: string }>("POST", `/patients/${patientId}/medications`, body),
  deleteMedication: (patientId: string, medicationId: string) =>
    request<void>("DELETE", `/patients/${patientId}/medications/${medicationId}`),

  getAdherence: (patientId: string, days = 7) =>
    request<Adherence>("GET", `/patients/${patientId}/adherence?days=${days}`),
  getToday: () => request<TodayPatient[]>("GET", "/today"),

  listAlerts: (unseenOnly: boolean) => request<Alert[]>("GET", `/alerts?unseenOnly=${unseenOnly}&take=50`),
  markAlertSeen: (id: string) => request<void>("POST", `/alerts/${id}/seen`),

  // Prescription service. Uploading reads the photo and can take about 30 seconds.
  listPrescriptions: () => prescriptionRequest<PrescriptionSummary[]>("GET", "/prescriptions"),
  getPrescription: (id: string) => prescriptionRequest<PrescriptionDetail>("GET", `/prescriptions/${id}`),
  uploadPrescription: (file: File) => {
    const form = new FormData();
    form.append("file", file);
    return prescriptionRequest<PrescriptionDetail>("POST", "/prescriptions", form);
  },
  deletePrescription: (id: string) => prescriptionRequest<void>("DELETE", `/prescriptions/${id}`),
  setPrescriptionItemStatus: (id: string, itemId: string, status: "Added" | "Rejected" | "Pending") =>
    prescriptionRequest<PrescriptionDetail>("POST", `/prescriptions/${id}/items/${itemId}/status`, { status }),
  confirmPrescription: (id: string) => prescriptionRequest<PrescriptionDetail>("POST", `/prescriptions/${id}/confirm`),
  /** The photo needs the Authorization header, so it is fetched as a blob (an <img src> cannot send it). */
  getPrescriptionImage: async (id: string): Promise<Blob> =>
    (await send(prescriptionBase(), "GET", `/prescriptions/${id}/image`)).blob(),
};
