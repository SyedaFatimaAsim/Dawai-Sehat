import { FormEvent, useState } from "react";
import { api, setToken } from "../api";
import { FormError } from "./FormError";

export function SignupForm({ onLoggedIn }: { onLoggedIn: () => void }) {
  const [name, setName] = useState("");
  const [email, setEmail] = useState("");
  const [password, setPassword] = useState("");
  const [whatsappNumber, setWhatsappNumber] = useState("");
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);

  async function submit(event: FormEvent) {
    event.preventDefault();
    setBusy(true);
    setError(null);
    try {
      await api.signup({ name, email, password, whatsappNumber });
      // Signup only creates the account, so log in right away with the same details.
      const result = await api.login(email, password);
      setToken(result.accessToken);
      onLoggedIn();
    } catch (e) {
      setError(e);
    } finally {
      setBusy(false);
    }
  }

  return (
    <form onSubmit={submit}>
      <h2>Create an account</h2>
      <label>
        Your name
        <input value={name} onChange={(e) => setName(e.target.value)} required />
      </label>
      <label>
        Email
        <input type="email" value={email} onChange={(e) => setEmail(e.target.value)} required />
      </label>
      <label>
        Password (8 characters or more, with a digit)
        <input type="password" value={password} onChange={(e) => setPassword(e.target.value)} required />
      </label>
      <label>
        Your WhatsApp number (alerts are sent here)
        <input
          value={whatsappNumber}
          onChange={(e) => setWhatsappNumber(e.target.value)}
          placeholder="92XXXXXXXXXX"
          required
        />
      </label>
      <FormError error={error} />
      <button type="submit" className="primary" disabled={busy} aria-busy={busy}>Sign up</button>
    </form>
  );
}
