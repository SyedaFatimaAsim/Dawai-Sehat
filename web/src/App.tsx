import { useEffect, useState } from "react";
import { clearToken, hasToken, onUnauthorized } from "./api";
import { AlertsPage } from "./components/AlertsPage";
import { AuthScreen } from "./components/AuthScreen";
import { PatientDetailPage } from "./components/PatientDetailPage";
import { PatientsPage } from "./components/PatientsPage";
import { TodayPage } from "./components/TodayPage";

// No router library: the screen is plain state. "patient" needs the id of the patient to show.
type Screen = { name: "today" } | { name: "patients" } | { name: "alerts" } | { name: "patient"; patientId: string };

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

  if (!loggedIn) return <AuthScreen onLoggedIn={() => setLoggedIn(true)} />;

  return (
    <div className="app">
      <header className="topbar">
        <strong>Dawai Sehat</strong>
        <nav>
          <button onClick={() => setScreen({ name: "today" })}>Today</button>
          <button onClick={() => setScreen({ name: "patients" })}>Patients</button>
          <button onClick={() => setScreen({ name: "alerts" })}>Alerts</button>
          <button className="logout" onClick={logOut}>Log out</button>
        </nav>
      </header>
      <main>
        {screen.name === "today" && <TodayPage />}
        {screen.name === "patients" && (
          <PatientsPage onOpenPatient={(patientId) => setScreen({ name: "patient", patientId })} />
        )}
        {screen.name === "patient" && (
          <PatientDetailPage patientId={screen.patientId} onBack={() => setScreen({ name: "patients" })} />
        )}
        {screen.name === "alerts" && <AlertsPage />}
      </main>
    </div>
  );
}
