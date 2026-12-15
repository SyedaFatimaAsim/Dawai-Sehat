import type { Alert, LoginResult, Medication, NewMedication, NewPatient, Patient, Signup, TodayPatient, UpdatePatient } from "./types";

// The one place that talks to the Care service.
// Local default = Care started with `dotnet run`. In a production build the address must be set: a build that
// silently points at localhost would only fail on the caregiver's phone.
const configuredUrl: string = import.meta.env.VITE_CARE_API_URL || "";
if (import.meta.env.PROD && configuredUrl === "") {
  throw new Error("VITE_CARE_API_URL is not set. Set it when you run `npm run build` (see docs/deployment-handoff.md).");
}
const baseUrl = (configuredUrl || "http://localhost:5070").replace(/\/+$/, "");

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

async function request<T>(method: string, path: string, body?: unknown): Promise<T> {
  const headers: Record<string, string> = {};
  if (body !== undefined) headers["Content-Type"] = "application/json";
  const sentToken = token;
  if (sentToken) headers["Authorization"] = `Bearer ${sentToken}`;

  let response: Response;
  try {
    response = await fetch(`${baseUrl}${path}`, {
      method,
      headers,
      body: body === undefined ? undefined : JSON.stringify(body),
    });
  } catch {
    throw new ApiError(0, "Cannot reach the server. Check your connection and try again.");
  }

  if (response.ok) {
    if (response.status === 204) return undefined as T;
    return (await response.json()) as T;
  }

  // 401 with a token = the token is expired or invalid: forget it and go back to login.
  // 401 without a token is just a wrong password at login, so the screen shows the message.
  if (response.status === 401 && sentToken) {
    clearToken();
    unauthorizedHandler?.();
  }
  throw await toApiError(response);
}

async function toApiError(response: Response): Promise<ApiError> {
  let data: { error?: string; title?: string; errors?: Record<string, string[]> } = {};
  try {
    data = await response.json();
  } catch {
    // The answer had no JSON body; use the generic message below.
  }
  const message = data.error ?? data.title ?? `Request failed (${response.status}).`;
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

  getToday: () => request<TodayPatient[]>("GET", "/today"),

  listAlerts: (unseenOnly: boolean) => request<Alert[]>("GET", `/alerts?unseenOnly=${unseenOnly}&take=50`),
  markAlertSeen: (id: string) => request<void>("POST", `/alerts/${id}/seen`),
};
