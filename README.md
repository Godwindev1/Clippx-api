# Clipx

- `backend/`: ASP.NET Core 9 API and FastJobs worker.
- `frontend/`: Astro one-page app.

## Run

Docker Desktop must be running for the ephemeral PostgreSQL FastJobs database:

```powershell
cd backend
dotnet run
```

```powershell
cd frontend
npm install
npm run dev
```

Set `MAX_UPLOAD_MB`, `FILE_TTL_MINUTES`, `ENABLE_YOUTUBE`, `FRONTEND_ORIGIN`, and `DB_CONNECTION_STRING` as needed.
