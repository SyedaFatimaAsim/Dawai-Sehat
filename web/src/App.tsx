import { useEffect, useState } from "react";
import { clearToken, hasToken, onUnauthorized, prescriptionsEnabled } from "./api";
import { AlertsPage } from "./components/AlertsPage";
import { AuthScreen } from "./components/AuthScreen";
import { PatientDetailPage } from "./components/PatientDetailPage";
import { PatientsPage } from "./components/PatientsPage";
import { PrescriptionsPage } from "./components/PrescriptionsPage";
import { TodayPage } from "./components/TodayPage";

// No router library: the screen is plain state. "patient" needs the id of the patient to show.
type Screen =
  | { name: "today" }
  | { name: "patients" }
  | { name: "prescriptions" }
  | { name: "alerts" }
  | { name: "patient"; patientId: string };

// "Prescriptions" is shown only when this build knows the address of the Prescription service.
const navItems = [
  { name: "today", label: "Today" },
  { name: "patients", label: "Patients" },
  ...(prescriptionsEnabled ? [{ name: "prescriptions", label: "Prescriptions" }] : []),
  { name: "alerts", label: "Alerts" },
] as const;

export function App() {
  const [loggedIn, setLoggedIn] = useState(hasToken());
  const [screen, setScreen] = useState<Screen>({ name: "today" });

  // A 401 from the server (expired token) sends the caregiver back to the login screen.
  useEffect(() => {
    onUnauthorized(() => setLoggedIn(false));
    return () => onUnauthorized(null);
  }, []);

  function logOut() {
    clearToken();
    setScreen({ name: "today" });
    setLoggedIn(false);
  }

  const current = screen.name === "patient" ? "patients" : screen.name;

  if (!loggedIn) return <AuthScreen onLoggedIn={() => setLoggedIn(true)} />;

  return (
    <div className="app">
      <header className="topbar">
        <div className="topbar-inner">
          <span className="brand">Dawai Sehat</span>
          <nav className="nav" aria-label="Main">
            {/* The patient detail screen belongs to "Patients", so that item stays marked. */}
            {navItems.map(({ name, label }) => (
              <button
                key={name}
                aria-current={current === name ? "page" : undefined}
                onClick={() => setScreen({ name } as Screen)}
              >
                {label}
              </button>
            ))}
            <button className="logout" onClick={logOut}>Log out</button>
          </nav>
        </div>
      </header>
      <main>
        {screen.name === "today" && <TodayPage />}
        {screen.name === "patients" && (
          <PatientsPage onOpenPatient={(patientId) => setScreen({ name: "patient", patientId })} />
        )}
        {screen.name === "patient" && (
          <PatientDetailPage patientId={screen.patientId} onBack={() => setScreen({ name: "patients" })} />
        )}
        {screen.name === "prescriptions" && <PrescriptionsPage />}
        {screen.name === "alerts" && <AlertsPage />}
      </main>
    </div>
  );
}
