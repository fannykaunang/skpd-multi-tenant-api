# Permanent QA Runbook

Run commands from `skpd-multi-tenant-api`.

```powershell
dotnet build skpd-multi-tenant-api.csproj
dotnet test tests\SecurityBaselineTests\SecurityBaselineTests.csproj
dotnet run --project tools\SectionContractRoleQa\SectionContractRoleQa.csproj -- --browser-smoke --public-render-smoke
```

The API must listen on `http://localhost:5102` and Next.js on `http://localhost:3005` for browser smoke. The QA tool reads `.env.local`, seeds hashed login OTP challenges, and writes reports/screenshots under `Docs/qa`.

The browser smoke also verifies the FASE 2 `/admin` root, temporary `/dashboard/**` 307 redirects, query preservation, safe anonymous return URL, session recovery to the original admin route, and role-specific navigation.

Frontend tests and build run from `../skpd-multi-tenant-web`:

```powershell
npm test
npm run build
```

Before deploying FASE 1.5, apply:

```powershell
dotnet run --project tools\SqlMigrationRunner\SqlMigrationRunner.csproj -- --file Docs\sql\002_phase_1_5_otp_security.sql
```
