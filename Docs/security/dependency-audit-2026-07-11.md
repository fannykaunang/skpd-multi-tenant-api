# Dependency Advisory Audit - 2026-07-11

Commands:

```powershell
dotnet package list --vulnerable --include-transitive
dotnet package list --outdated
dotnet nuget why skpd-multi-tenant-api.csproj Microsoft.OpenApi
```

| Package | Installed | Ownership | Severity | First patched | Latest observed | Upgrade risk |
| --- | --- | --- | --- | --- | --- | --- |
| MailKit | 4.15.0 | Direct | Moderate | 4.16.0 | 4.17.0 | Low-medium; retest SMTP TLS negotiation and authentication. |
| MimeKit | 4.15.0 | Transitive via MailKit | Moderate | 4.15.1 | Follows MailKit | Low-medium; address parsing becomes stricter. |
| Microsoft.OpenApi | 2.3.0 | Transitive via Microsoft.AspNetCore.OpenApi and Swashbuckle | High | 2.7.5 on 2.x | Parent-dependent | Medium; Swagger/OpenAPI generation and schema behavior must be regression-tested. |

Other outdated direct dependencies:

| Package | Installed | Latest observed | Risk estimate |
| --- | --- | --- | --- |
| BCrypt.Net-Next | 4.0.3 | 4.2.0 | Low-medium; verify existing password hashes. |
| DotNetEnv | 3.1.1 | 3.2.0 | Low. |
| Microsoft.AspNetCore.Authentication.JwtBearer | 10.0.0-preview.7 | 10.0.9 | Medium-high; preview-to-stable authentication behavior. |
| Microsoft.AspNetCore.OpenApi | 10.0.0-preview.7 | 10.0.9 | Medium-high; preview-to-stable API plus OpenAPI transitive change. |
| MySqlConnector | 2.4.0 | 2.6.1 | Medium; connection, transaction, and date/time regression tests required. |
| Swashbuckle.AspNetCore | 10.0.1 | 10.2.3 | Low-medium; regenerate and compare Swagger documents. |

Recommended separate dependency commit:

1. Upgrade MailKit to at least 4.16.0, preferably 4.17.0, and verify MimeKit resolves patched.
2. Upgrade the two ASP.NET preview packages to stable 10.0.9 and Swashbuckle to 10.2.3 together; confirm Microsoft.OpenApi resolves to at least 2.7.5.
3. Run auth, SMTP/OTP delivery, Swagger generation, all integration tests, and browser QA.
4. Upgrade BCrypt, DotNetEnv, and MySqlConnector in a later maintenance commit to keep rollback scope small.

No dependency was upgraded during FASE 1.5.

Advisories:

- https://github.com/advisories/GHSA-9j88-vvj5-vhgr
- https://github.com/advisories/GHSA-g7hc-96xr-gvvx
- https://github.com/advisories/GHSA-v5pm-xwqc-g5wc
