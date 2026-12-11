import { ApiError } from "../api";

/** Shows what the server said: the general message, and one line per field with a validation problem. */
export function FormError({ error }: { error: unknown }) {
  if (!error) return null;
  if (!(error instanceof ApiError)) return <p role="alert" className="error">Something went wrong.</p>;

  const lines = Object.entries(error.fieldErrors).flatMap(([field, messages]) =>
    messages.map((message) => `${field}: ${message}`),
  );
  return (
    <div role="alert" className="error">
      {lines.length === 0 && <p>{error.message}</p>}
      {lines.map((line) => (
        <p key={line}>{line}</p>
      ))}
    </div>
  );
}
