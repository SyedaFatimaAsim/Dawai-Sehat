import type { ReactNode } from "react";

/** Shown while a screen waits for its first answer from the server. */
export function Loading({ what }: { what: string }) {
  return (
    <div className="state" role="status">
      <span className="spinner" aria-hidden="true" />
      Loading {what}...
    </div>
  );
}

/** Shown when a list is empty: tells the caregiver what that means and what to do next. */
export function EmptyState({ children }: { children: ReactNode }) {
  return <p className="state">{children}</p>;
}
