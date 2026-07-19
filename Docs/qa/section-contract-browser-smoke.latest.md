# Section Contract Browser Smoke

Generated at: 2026-07-19 20.20.38 +09:00
Driver: Chrome CDP headless
Note: QA permission profiles use same-origin browser auth before visual assertions.
Frontend: `http://localhost:3005`
API: `http://localhost:5102/api/v1`
QA same-origin rewrite preflight: PASS frontend=200 csrf=200 publicApi=401 reason=-
Admin root: `/admin` -> `/admin/dashboard` (PASS)
Anonymous protected route: `/admin/berita` -> `/auth/login?returnUrl=%2Fadmin%2Fberita` (PASS)
Expired access with valid refresh: `/admin/skpd` -> `/admin/skpd` (PASS)

Legacy redirects:
```text
PASS 307 /dashboard -> /admin/dashboard
PASS 307 /dashboard/skpd -> /admin/skpd
PASS 307 /dashboard/berita/tambah -> /admin/berita/tambah
PASS 307 /dashboard/skpd?page=2 -> /admin/skpd?page=2
```

| QA permission profile | Sidebar | Allowed routes | Blocked redirects | Screenshot | Result |
| --- | --- | --- | --- | --- | --- |
| sections-only | PASS | PASS | PASS | `E:\Web\skpd-multi-tenant\skpd-multi-tenant-api\Docs\qa\screenshots\section-contract-sections-only-dashboard.png` | PASS |
| templates-only | PASS | PASS | PASS | `E:\Web\skpd-multi-tenant\skpd-multi-tenant-api\Docs\qa\screenshots\section-contract-templates-only-dashboard.png` | PASS |
| hero-only | PASS | PASS | PASS | `E:\Web\skpd-multi-tenant\skpd-multi-tenant-api\Docs\qa\screenshots\section-contract-hero-only-dashboard.png` | PASS |

## sections-only

User: `qa_section_contract_sections`
User ID: `7`
SKPD ID: `1`
Roles: -
Permissions: `manage_skpd_sections`
Browser auth: PASS csrf=200 login=200 verifyOtp=200 authMe=200 reason=-
Cookie metadata:
```text
skpd-access; domain=localhost; path=/; secure=False; httpOnly=True; sameSite=Lax; expiry=True
skpd-csrf; domain=localhost; path=/; secure=False; httpOnly=True; sameSite=Lax; expiry=False
```
Screenshot: `E:\Web\skpd-multi-tenant\skpd-multi-tenant-api\Docs\qa\screenshots\section-contract-sections-only-dashboard.png`

Allowed routes:
```text
PASS /admin/sections -> /admin/sections
PASS /admin/sections/tambah -> /admin/sections/tambah
PASS /admin/section-definitions -> /admin/section-definitions
PASS /admin/hero -> /admin/hero
PASS /admin/hero-slides -> /admin/hero-slides
```
Blocked redirects:
```text
PASS /admin/template-sections -> /admin/dashboard
```

## templates-only

User: `qa_section_contract_templates`
User ID: `8`
SKPD ID: `1`
Roles: -
Permissions: `manage_templates`
Browser auth: PASS csrf=200 login=200 verifyOtp=200 authMe=200 reason=-
Cookie metadata:
```text
skpd-access; domain=localhost; path=/; secure=False; httpOnly=True; sameSite=Lax; expiry=True
skpd-csrf; domain=localhost; path=/; secure=False; httpOnly=True; sameSite=Lax; expiry=False
```
Screenshot: `E:\Web\skpd-multi-tenant\skpd-multi-tenant-api\Docs\qa\screenshots\section-contract-templates-only-dashboard.png`

Allowed routes:
```text
PASS /admin/section-definitions -> /admin/section-definitions
PASS /admin/template-sections -> /admin/template-sections
```
Blocked redirects:
```text
PASS /admin/sections -> /admin/dashboard
PASS /admin/sections/tambah -> /admin/dashboard
PASS /admin/hero -> /admin/dashboard
PASS /admin/hero-slides -> /admin/dashboard
```

## hero-only

User: `qa_section_contract_hero`
User ID: `9`
SKPD ID: `1`
Roles: -
Permissions: `manage_skpd_hero_settings`
Browser auth: PASS csrf=200 login=200 verifyOtp=200 authMe=200 reason=-
Cookie metadata:
```text
skpd-access; domain=localhost; path=/; secure=False; httpOnly=True; sameSite=Lax; expiry=True
skpd-csrf; domain=localhost; path=/; secure=False; httpOnly=True; sameSite=Lax; expiry=False
```
Screenshot: `E:\Web\skpd-multi-tenant\skpd-multi-tenant-api\Docs\qa\screenshots\section-contract-hero-only-dashboard.png`

Allowed routes:
```text
PASS /admin/hero -> /admin/hero
PASS /admin/hero-slides -> /admin/hero-slides
```
Blocked redirects:
```text
PASS /admin/sections -> /admin/dashboard
PASS /admin/sections/tambah -> /admin/dashboard
PASS /admin/section-definitions -> /admin/dashboard
PASS /admin/template-sections -> /admin/dashboard
```

