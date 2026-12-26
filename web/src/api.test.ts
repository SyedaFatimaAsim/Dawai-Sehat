import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { ApiError, api, clearToken, hasToken, onUnauthorized, resolvePrescriptionBaseUrl, setToken } from "./api";

function reply(status: number, body?: unknown): Response {
  return new Response(body === undefined ? null : JSON.stringify(body), { status });
}

describe("api client", () => {
  const fetchMock = vi.fn();

  beforeEach(() => {
    fetchMock.mockReset();
    vi.stubGlobal("fetch", fetchMock);
    clearToken();
    onUnauthorized(null);
  });

  afterEach(() => vi.unstubAllGlobals());

  // WEB-01
  it("sends the token in the Authorization header", async () => {
    setToken("test-token");
    fetchMock.mockResolvedValue(reply(200, []));

    await api.listPatients();

    const [url, init] = fetchMock.mock.calls[0];
    expect(url).toMatch(/\/patients$/);
    expect(init.headers["Authorization"]).toBe("Bearer test-token");
  });

  // WEB-02
  it("sends no Authorization header when there is no token", async () => {
    fetchMock.mockResolvedValue(reply(200, { accessToken: "t", expiresAt: "2030-01-01T00:00:00Z" }));

    await api.login("caregiver@example.test", "pw");

    expect(fetchMock.mock.calls[0][1].headers["Authorization"]).toBeUndefined();
  });

  // WEB-03
  it("on 401 with a token: forgets the token and tells the app", async () => {
    setToken("expired-token");
    const handler = vi.fn();
    onUnauthorized(handler);
    fetchMock.mockResolvedValue(reply(401));

    await expect(api.listPatients()).rejects.toBeInstanceOf(ApiError);

    expect(hasToken()).toBe(false);
    expect(sessionStorage.getItem("dawai.token")).toBeNull();
    expect(handler).toHaveBeenCalledOnce();
  });

  // WEB-04
  it("a wrong password (401 without a token) shows the server message and does not log out", async () => {
    const handler = vi.fn();
    onUnauthorized(handler);
    fetchMock.mockResolvedValue(reply(401, { error: "Invalid email or password." }));

    await expect(api.login("a@example.test", "bad")).rejects.toThrow("Invalid email or password.");

    expect(handler).not.toHaveBeenCalled();
  });

  // WEB-05
  it("keeps the token in sessionStorage and never in localStorage", () => {
    setToken("test-token");

    expect(sessionStorage.getItem("dawai.token")).toBe("test-token");
    expect(localStorage.length).toBe(0);
  });

  // WEB-06
  it("a 400 answer carries the field errors from the server", async () => {
    fetchMock.mockResolvedValue(reply(400, { title: "One or more validation errors occurred.", errors: { times: ["Times must not repeat."] } }));

    const error = await api.createMedication("p1", { name: "x", doseQuantity: 1, instructions: "any_time", times: [] }).catch((e) => e);

    expect(error.status).toBe(400);
    expect(error.fieldErrors).toEqual({ times: ["Times must not repeat."] });
  });

  // WEB-07
  it("handles 204 without a body", async () => {
    setToken("test-token");
    fetchMock.mockResolvedValue(reply(204));

    await expect(api.markAlertSeen("a1")).resolves.toBeUndefined();
    expect(fetchMock.mock.calls[0][1].method).toBe("POST");
  });

  // WEB-08
  it("a network failure becomes an ApiError with status 0", async () => {
    fetchMock.mockRejectedValue(new TypeError("Failed to fetch"));

    await expect(api.listPatients()).rejects.toMatchObject({ status: 0 });
  });

  // WEB-27
  it("asks GET /today with the token and returns the patients with their doses", async () => {
    setToken("test-token");
    const answer = [{ patientId: "p1", patientName: "Test Patient", doses: [] }];
    fetchMock.mockResolvedValue(reply(200, answer));

    const result = await api.getToday();

    const [url, init] = fetchMock.mock.calls[0];
    expect(url).toMatch(/\/today$/);
    expect(init.method).toBe("GET");
    expect(init.headers["Authorization"]).toBe("Bearer test-token");
    expect(result).toEqual(answer);
  });

  // WEB-57
  it("uploads the photo as multipart to the Prescription service with the same token, without a JSON content type", async () => {
    setToken("test-token");
    fetchMock.mockResolvedValue(reply(201, { id: "rx1", status: "Ready", items: [] }));
    const file = new File(["x"], "photo.jpg", { type: "image/jpeg" });

    await api.uploadPrescription(file);

    const [url, init] = fetchMock.mock.calls[0];
    expect(url).toBe("http://localhost:5071/prescriptions");
    expect(init.method).toBe("POST");
    expect(init.headers["Authorization"]).toBe("Bearer test-token");
    expect(init.headers["Content-Type"]).toBeUndefined(); // the browser adds the multipart boundary
    expect(init.body).toBeInstanceOf(FormData);
    expect((init.body as FormData).get("file")).toBeInstanceOf(File);
  });

  // WEB-58
  it("a 401 from the Prescription service also sends the caregiver back to login", async () => {
    setToken("expired-token");
    const handler = vi.fn();
    onUnauthorized(handler);
    fetchMock.mockResolvedValue(reply(401));

    await expect(api.listPrescriptions()).rejects.toBeInstanceOf(ApiError);

    expect(hasToken()).toBe(false);
    expect(handler).toHaveBeenCalledOnce();
  });

  // WEB-59
  it("fetches the photo as a blob with the token and sends the item status as JSON", async () => {
    setToken("test-token");
    fetchMock.mockResolvedValueOnce(new Response(new Blob(["img"]), { status: 200 }));
    const blob = await api.getPrescriptionImage("rx1");
    expect(blob).toBeInstanceOf(Blob);
    expect(fetchMock.mock.calls[0][0]).toBe("http://localhost:5071/prescriptions/rx1/image");
    expect(fetchMock.mock.calls[0][1].headers["Authorization"]).toBe("Bearer test-token");

    fetchMock.mockResolvedValueOnce(reply(200, { id: "rx1", items: [] }));
    await api.setPrescriptionItemStatus("rx1", "i1", "Added");
    const [url, init] = fetchMock.mock.calls[1];
    expect(url).toBe("http://localhost:5071/prescriptions/rx1/items/i1/status");
    expect(init.body).toBe(JSON.stringify({ status: "Added" }));
  });

  // WEB-60
  it("a production build without a Prescription address hides the screen and does not throw", () => {
    expect(resolvePrescriptionBaseUrl("", true)).toBeNull();
    expect(resolvePrescriptionBaseUrl(undefined, true)).toBeNull();
    expect(resolvePrescriptionBaseUrl("   ", true)).toBeNull();
    expect(resolvePrescriptionBaseUrl("", false)).toBe("http://localhost:5071");
    expect(resolvePrescriptionBaseUrl("https://rx.example.test/", true)).toBe("https://rx.example.test");
  });

  // WEB-109
  it("a 429 says how long to wait, from Retry-After; under a minute or no header = a moment; also for login; no logout", async () => {
    const handler = vi.fn();
    onUnauthorized(handler);
    const tooMany = (retryAfter?: string) =>
      new Response(JSON.stringify({ error: "Too many requests." }), {
        status: 429,
        headers: retryAfter === undefined ? {} : { "Retry-After": retryAfter },
      });

    fetchMock.mockResolvedValueOnce(tooMany("45"));
    await expect(api.login("a@example.test", "pw")).rejects.toThrow("Too many attempts. Please wait a moment and try again.");
    fetchMock.mockResolvedValueOnce(tooMany());
    await expect(api.login("a@example.test", "pw")).rejects.toThrow("Please wait a moment and try again.");
    fetchMock.mockResolvedValueOnce(tooMany("300"));
    await expect(api.login("a@example.test", "pw")).rejects.toThrow("Too many attempts. Please wait about 5 minutes and try again.");
    fetchMock.mockResolvedValueOnce(tooMany("61"));
    await expect(api.listPatients()).rejects.toMatchObject({ status: 429, message: "Too many attempts. Please wait about 2 minutes and try again." });

    expect(handler).not.toHaveBeenCalled();
  });

  // WEB-110
  it("a 429 with a long Retry-After says hours", async () => {
    fetchMock.mockResolvedValueOnce(new Response("{}", { status: 429, headers: { "Retry-After": "3600" } }));
    await expect(api.signup({ name: "A", email: "a@example.test", password: "pw", whatsappNumber: "92XXXXXXXXXX" }))
      .rejects.toThrow("Too many attempts. Please wait about 1 hour and try again.");

    fetchMock.mockResolvedValueOnce(new Response("{}", { status: 429, headers: { "Retry-After": "5400" } }));
    await expect(api.listPatients()).rejects.toThrow("Please wait about 2 hours and try again.");
  });
});
