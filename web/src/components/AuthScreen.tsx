import { useState } from "react";
import { LoginForm } from "./LoginForm";
import { SignupForm } from "./SignupForm";

export function AuthScreen({ onLoggedIn }: { onLoggedIn: () => void }) {
  const [mode, setMode] = useState<"login" | "signup">("login");

  return (
    <div className="auth">
      <h1>Dawai Sehat</h1>
      {mode === "login" ? <LoginForm onLoggedIn={onLoggedIn} /> : <SignupForm onLoggedIn={onLoggedIn} />}
      <p className="auth-switch">
        <button className="link" onClick={() => setMode(mode === "login" ? "signup" : "login")}>
          {mode === "login" ? "Create an account" : "I already have an account"}
        </button>
      </p>
    </div>
  );
}
