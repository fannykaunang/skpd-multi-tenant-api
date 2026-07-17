# Section Contract Browser Smoke

Generated at: 2026-07-12 01.31.15 +09:00
Driver: Chrome CDP headless
Note: Sidebar groups are expanded before visual menu assertions.
Frontend: `http://localhost:3005`
API: `http://localhost:5102/api/v1`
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

| Role | Sidebar | Allowed routes | Blocked redirects | Screenshot | Result |
| --- | --- | --- | --- | --- | --- |
| sections-only | PASS | PASS | PASS | `E:\Web\skpd-multi-tenant\skpd-multi-tenant-api\Docs\qa\screenshots\section-contract-sections-only-dashboard.png` | PASS |
| templates-only | PASS | PASS | PASS | `E:\Web\skpd-multi-tenant\skpd-multi-tenant-api\Docs\qa\screenshots\section-contract-templates-only-dashboard.png` | PASS |
| hero-only | PASS | PASS | PASS | `E:\Web\skpd-multi-tenant\skpd-multi-tenant-api\Docs\qa\screenshots\section-contract-hero-only-dashboard.png` | PASS |

## sections-only

User: `qa_section_contract_sections`
Permissions: `manage_skpd_sections`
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
Permissions: `manage_templates`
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
Permissions: `manage_skpd_hero_settings`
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

