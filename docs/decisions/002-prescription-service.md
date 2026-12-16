# ADR 002: Prescription service (photo, Gemini, RAG)

Status: Accepted · Date: 16 Dec 2026 · Owner: Fatima

## Context

A caregiver wants to photograph a prescription and get a draft list of medicines, instead of typing each one. This work is slow, depends on an external AI model and needs its own data (a medicine catalog with embeddings). ADR 001 already decided that this is the third service, with its own database `prescription_db`. This ADR records the choices for building it.

## Decision

1. **Own service `DawaiSehat.Prescription`**, own database, as in ADR 001. If Gemini is slow or down, reminders and caregiver alerts are not affected.
2. **pgvector and pg_trgm in the same PostgreSQL server.** The medicine catalog is small (thousands of rows). Trigram search handles spelling mistakes in brand names; vector search handles meaning. No separate vector database to run. The vector index is added later, when the catalog is loaded.
3. **Gemini through `Microsoft.Extensions.AI`, added later.** The service depends on an interface, not on Google. Tests use a fake. No API key is needed for the skeleton.
4. **Drafts belong to the caregiver id from the JWT `sub` claim.** The patient is chosen only when the caregiver confirms the draft. Prescription keeps no copy of patients and never calls Care to read them (ADR 001, rules 2 and 3).
5. **The dashboard calls Prescription directly for now.** The Gateway (YARP) is not built. Prescription has its own CORS setting `Cors:AllowedOrigins` (same as Care) and validates the same JWT. When the Gateway exists, the dashboard talks to the Gateway only.
6. **Images are stored in the database (`bytea`, at most 5 MB) for now.** It is the simplest thing that works and needs no cloud setup. Moving them to S3 later changes one column into an object key.
7. **Confirmed medicines are added by the dashboard through Care's existing API** (`POST /patients/{id}/medications`). No new event is needed now. Prescription only marks the draft as confirmed.
8. **`extraction_runs` stores model name, token counts, duration and error type, never prescription content**, so usage can be measured without keeping health data in logs or metrics.

## Alternatives considered

| Option | Why not chosen |
|---|---|
| Add extraction to Care | A slow external call would share a process with login and alerts; contradicts ADR 001 |
| Separate vector database (Qdrant, Pinecone) | One more thing to run and pay for; pgvector is enough for this catalog size |
| Prescription calls Care to check the patient | A synchronous chain between services (forbidden by ADR 001); the patient is picked at confirm time instead |
| Prescription publishes a "confirmed" event that Care consumes | More moving parts for no gain now; the dashboard already knows Care's API |

## Consequences and risks

- **The same JWT signing key must be deployed to Care and Prescription** (`Jwt__SigningKey`, `Jwt__Issuer`, `Jwt__Audience`). If they differ, every Prescription call returns 401. Prescription only validates tokens; only Care issues them. The key is a secret and is never committed.
- The dashboard needs two API addresses until the Gateway exists.
- Images in the database make the database grow; the 5 MB limit and a later move to S3 keep this under control.
- The `pgvector` extension must exist on the production PostgreSQL server (the migration runs `CREATE EXTENSION`; the database user needs the right to create it, or Fatima creates it once).
