import { render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { api, hasToken, clearToken, ApiError } from "../api";
import { LoginForm } from "./LoginForm";

describe("LoginForm", () => {
  beforeEach(() => {
    vi.restoreAllMocks();
    clearToken();
  });

  // WEB-09
  it("logs in, keeps the token and tells the app", async () => {
    vi.spyOn(api, "login").mockResolvedValue({ accessToken: "test-token", expiresAt: "2030-01-01T00:00:00Z" });
    const onLoggedIn = vi.fn();
    render(<LoginForm onLoggedIn={onLoggedIn} />);

    await userEvent.type(screen.getByLabelText("Email"), "caregiver@example.test");
    await userEvent.type(screen.getByLabelText("Password"), "Passw0rd-test");
    await userEvent.click(screen.getByRole("button", { name: "Log in" }));

    expect(api.login).toHaveBeenCalledWith("caregiver@example.test", "Passw0rd-test");
    expect(hasToken()).toBe(true);
    expect(onLoggedIn).toHaveBeenCalledOnce();
  });

  // WEB-10
  it("shows the server message when the login is refused", async () => {
    vi.spyOn(api, "login").mockRejectedValue(new ApiError(401, "Invalid email or password."));
    const onLoggedIn = vi.fn();
    render(<LoginForm onLoggedIn={onLoggedIn} />);

    await userEvent.type(screen.getByLabelText("Email"), "caregiver@example.test");
    await userEvent.type(screen.getByLabelText("Password"), "wrong");
    await userEvent.click(screen.getByRole("button", { name: "Log in" }));

    expect(await screen.findByRole("alert")).toHaveTextContent("Invalid email or password.");
    expect(onLoggedIn).not.toHaveBeenCalled();
    expect(hasToken()).toBe(false);
  });
});
