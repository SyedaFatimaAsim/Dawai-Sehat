import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { ApiError, api, clearToken, hasToken, onUnauthorized, setToken } from "./api";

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
});
