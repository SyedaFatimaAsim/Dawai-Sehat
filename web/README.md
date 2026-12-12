# Dawai Sehat dashboard

Caregiver web app: login, today's status, patients, medicines and alerts. React + TypeScript (Vite), plain CSS. It talks only to the Care service.

## Run locally

1. Start Care (it needs its database and a JWT key, see `src/DawaiSehat.Care/DawaiSehat.Care.http`):
   `dotnet run --project src/DawaiSehat.Care` (listens on `http://localhost:5070`), or start everything through the AppHost.
   In Development Care already allows the dashboard address `http://localhost:5173` (CORS).
2. In `web/`:
   ```
   npm ci
   cp .env.example .env.local   # only if Care is NOT on http://localhost:5070 (the default)
   npm run dev
   ```
3. Open http://localhost:5173.

Care must be reachable at `VITE_CARE_API_URL` (default `http://localhost:5070`). If it runs elsewhere, for example under Aspire on another port (check the Aspire dashboard), set the variable in `web/.env.local` and restart `npm run dev`. `.env.local` is ignored by git; never commit a real `.env`.

## Commands

| Command | What it does |
|---|---|
| `npm run dev` | Dev server on port 5173 |
| `npm test` | Vitest tests (fake `fetch`, no Care needed) |
| `npm run build` | Type check and production build into `dist/` |

## How it is built

- `src/api.ts`: the only file that calls Care. Keeps the token (memory + `sessionStorage`) and handles 401.
- `src/components/`: one small component per screen or form.
- Screens: Today (default after login: each patient's doses of today with a status badge, refreshed every 15 s; the status is written as a word, the colour only helps; "No record" means the app has no answer for a dose whose time is long past, it does not mean missed), Patients, Alerts. The top bar has the three buttons and a visible Log out button.
- No router library: `App.tsx` keeps the current screen in state.
- The login response has `expiresAt`, but the dashboard ignores it: an expired token simply comes back as a 401, and the app returns to the login screen.
- Times from the server are UTC; `src/time.ts` shows them in Asia/Karachi.

Deployment notes (build variable, CORS setting on Care): `docs/deployment-handoff.md`.
