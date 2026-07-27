# FASE 5A.1 API Release Foundation

## Runtime contract

- Build SDK: .NET SDK `10.0.301`, enforced by `global.json` with no roll-forward.
- Target framework: `net10.0`.
- Production publish target: `linux-x64`, framework-dependent.
- Production ASP.NET Core runtime: `UNKNOWN - MUST INVENTORY`, then pin to a
  supported .NET 10 patch compatible with the build SDK.
- MySQL compatibility baseline: MySQL 8; production patch level is
  `UNKNOWN - MUST INVENTORY`.
- Production OS, architecture confirmation, and Nginx version are
  `UNKNOWN - MUST INVENTORY`.

## Reproducible restore and publish

Run locked restore for the API, tests, and every shipped tool. A missing or
changed transitive package must fail instead of silently updating the lock.

```powershell
dotnet restore skpd-multi-tenant-api.csproj --locked-mode
dotnet restore tests/SecurityBaselineTests/SecurityBaselineTests.csproj --locked-mode
dotnet build skpd-multi-tenant-api.csproj -c Release --no-restore
dotnet test tests/SecurityBaselineTests/SecurityBaselineTests.csproj -c Release --no-restore
dotnet publish skpd-multi-tenant-api.csproj -c Release -r linux-x64 --self-contained false --no-restore
```

Do not install or update NuGet packages on the production server. Upgrade the
SDK or a package only in a dedicated branch: update the exact pin, regenerate
locks, run tests and vulnerability scans, then issue a new paired release.

## Environment and OpenAPI

The backend accepts only `Development`, `QA`, `Staging`, and `Production`.
Development may load `.env.local`; QA requires `ALLOW_QA_LOCAL_ENV=true`;
Staging and Production ignore it. OpenAPI defaults on only in Development/QA.
Staging requires explicit enablement plus edge IP protection; Production
rejects enablement.

Canonical CORS keys use the `Cors` section, for example
`Cors__AllowedOrigins__0`. `AppCors__*` is not supported.

## FASE 5A.1 acceptance runner

`tools/run-phase5a1-acceptance.ps1` verifies exact source commits, performs all
locked frontend/backend gates, starts isolated QA services, and records each
role/browser/public/CSS/media/metadata/sitemap/cleanup stage with PASS, FAIL, or
SKIPPED plus duration and a sanitized reason. It requires an explicit QA
database allowlist and keeps artifact packaging/manifest finalization out of
the pre-merge run.

## FASE 5A.1-R2 source provenance

The original `phase-5a1-complete` release is retained but superseded for deployment
because its text checksums depended on Windows working-tree EOL conversion. The R2
contract, replacement lineage, and exact Git-blob policy are documented in
`Docs/release-integrity-r2.md`.
