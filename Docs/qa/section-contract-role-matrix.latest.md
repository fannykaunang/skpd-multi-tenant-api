# Section Contract Role QA Matrix

Generated at: 2026-07-20 01.11.18 +09:00
API base: `http://localhost:5102/api/v1`
SKPD ID: `1`
Template ID: `1`

Auth path: QA tool seeds one login OTP in `otp_codes`, then uses real `/auth/verify-otp`, `/auth/me`, and `/auth/refresh`. It does not call `/auth/login`, so SMTP delivery is not required.

## Live Permissions

| Role | User | Permission after login | Permission after refresh | Result |
| --- | --- | --- | --- | --- |
| manage_skpd_sections only | `qa_section_contract_sections` | `manage_skpd_sections` | `manage_skpd_sections` | PASS |
| manage_templates only | `qa_section_contract_templates` | `manage_templates` | `manage_templates` | PASS |
| manage_skpd_hero_settings only | `qa_section_contract_hero` | `manage_skpd_hero_settings` | `manage_skpd_hero_settings` | PASS |

## Menu And Dashboard Guard Expectation

| Role | Hero SKPD | Section SKPD | Definisi Section | SKPD Sections | Template Sections |
| --- | --- | --- | --- | --- | --- |
| manage_skpd_sections only | ALLOW | ALLOW | ALLOW | ALLOW | BLOCK |
| manage_templates only | BLOCK | ALLOW | ALLOW | BLOCK | ALLOW |
| manage_skpd_hero_settings only | ALLOW | BLOCK | BLOCK | BLOCK | BLOCK |

## API Status Matrix After Refresh

| Role | Check | Expected | Actual | Result |
| --- | --- | --- | --- | --- |
| manage_skpd_sections only | GET /section-definitions | 200 OK | 200 OK | PASS |
| manage_skpd_sections only | GET /skpd-sections | 200 OK | 200 OK | PASS |
| manage_skpd_sections only | GET /template-sections | 403 Forbidden | 403 Forbidden | PASS |
| manage_skpd_sections only | GET /skpd-hero-settings | 200 OK | 200 OK | PASS |
| manage_templates only | GET /section-definitions | 200 OK | 200 OK | PASS |
| manage_templates only | GET /skpd-sections | 403 Forbidden | 403 Forbidden | PASS |
| manage_templates only | GET /template-sections | 200 OK | 200 OK | PASS |
| manage_templates only | GET /skpd-hero-settings | 403 Forbidden | 403 Forbidden | PASS |
| manage_skpd_hero_settings only | GET /section-definitions | 403 Forbidden | 403 Forbidden | PASS |
| manage_skpd_hero_settings only | GET /skpd-sections | 403 Forbidden | 403 Forbidden | PASS |
| manage_skpd_hero_settings only | GET /template-sections | 403 Forbidden | 403 Forbidden | PASS |
| manage_skpd_hero_settings only | GET /skpd-hero-settings | 200 OK | 200 OK | PASS |
