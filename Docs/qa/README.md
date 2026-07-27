# Permanent QA Runbook

Run commands from `skpd-multi-tenant-api`.

QA tools that create fixtures require an explicit mutation guard before they
open the database. Configure these non-secret values in the process environment
or the selected QA env file:

```text
ASPNETCORE_ENVIRONMENT=QA
ALLOW_QA_DATABASE_MUTATION=true
QA_DATABASE_ALLOWED_HOSTS=<EXACT_QA_DB_HOST:PORT>
QA_DATABASE_ALLOWED_NAMES=<EXACT_QA_DATABASE_NAME>
```

Production and Staging are rejected even when the mutation flag is true. The
tools report only a one-way `qa-db:*` label and never print the connection
string or database credentials.

```powershell
dotnet build skpd-multi-tenant-api.csproj
dotnet test tests\SecurityBaselineTests\SecurityBaselineTests.csproj
dotnet run --project tools\SectionContractRoleQa\SectionContractRoleQa.csproj -- --browser-smoke --public-render-smoke
```

The API must listen on `http://localhost:5102` and Next.js on `http://localhost:3005` for browser smoke. The QA tool reads `.env.local`, seeds hashed login OTP challenges, and writes reports/screenshots under `Docs/qa`.

The browser smoke also verifies the FASE 2 `/admin` root, temporary `/dashboard/**` 307 redirects, query preservation, safe anonymous return URL, session recovery to the original admin route, and role-specific navigation.

FASE 5A.1 acceptance dapat diulang dengan satu command. Isi explicit QA
database allowlist lebih dahulu; script menolak Production dan tidak membaca
allowlist dari connection string secara implisit.

```powershell
$env:ALLOW_QA_DATABASE_MUTATION='true'
$env:QA_DATABASE_ALLOWED_HOSTS='<QA_DB_HOST>:<PORT>'
$env:QA_DATABASE_ALLOWED_NAMES='<QA_DB_NAME>'

.\tools\run-phase5a1-acceptance.ps1 `
  -ExpectedFrontendCommit '<40-char frontend commit>' `
  -ExpectedBackendCommit '<40-char backend commit>'
```

Stage artifact packaging dan manifest finalization tetap `SKIPPED` pada run
feature branch. Keduanya dijalankan hanya setelah review, merge ke branch utama,
dan tag `phase-5a1-complete` tersedia.

Frontend tests and build run from `../skpd-multi-tenant-web`:

```powershell
npm test
npm run build
```

The permanent production-mode QA rewrite additionally requires:

```text
SKPD_DEPLOYMENT_ENV=qa
SKPD_QA_API_REWRITE=1
```

Before deploying FASE 1.5, apply:

```powershell
dotnet run --project tools\SqlMigrationRunner\SqlMigrationRunner.csproj -- --file Docs\sql\002_phase_1_5_otp_security.sql
```
