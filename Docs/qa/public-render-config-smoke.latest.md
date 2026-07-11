# Public Render Config QA

Generated at: 2026-07-11 22.39.13 +09:00
API: `http://localhost:5102/api/v1`
Frontend: `http://localhost:3005`
Public host: `qa-render-contract.local.test`
Driver: Chrome CDP headless

## Seed

SKPD: `33` / `qa-render-contract` / `QA Render Contract SKPD`
Template: `3` / `qa-render-contract-template`

## Checks

| Check | Expected | Actual | Result |
| --- | --- | --- | --- |
| Warm cache hero title | `QA Render Hero Marker` | `QA Render Hero Marker` | PASS |
| Response status | `success` | `success` | PASS |
| Tenant slug | `qa-render-contract` | `qa-render-contract` | PASS |
| Tenant active | `true` | `true` | PASS |
| Theme template code | `qa-render-contract-template` | `qa-render-contract-template` | PASS |
| Section order | `QA_RENDER_TEMPLATE_FALLBACK, QA_RENDER_HERO, QA_RENDER_ABOUT, QA_RENDER_NEWS` | `QA_RENDER_TEMPLATE_FALLBACK, QA_RENDER_HERO, QA_RENDER_ABOUT, QA_RENDER_NEWS` | PASS |
| Section exists: QA_RENDER_TEMPLATE_FALLBACK | `present` | `present` | PASS |
| Section exists: QA_RENDER_HERO | `present` | `present` | PASS |
| Section exists: QA_RENDER_ABOUT | `present` | `present` | PASS |
| Section exists: QA_RENDER_NEWS | `present` | `present` | PASS |
| Renderer registered: QA_RENDER_TEMPLATE_FALLBACK | `registered` | `registered` | PASS |
| Data source registered: QA_RENDER_TEMPLATE_FALLBACK | `registered` | `registered` | PASS |
| Renderer/data-source pair: QA_RENDER_TEMPLATE_FALLBACK | `allowed` | `allowed` | PASS |
| Renderer registered: QA_RENDER_HERO | `registered` | `registered` | PASS |
| Data source registered: QA_RENDER_HERO | `registered` | `registered` | PASS |
| Renderer/data-source pair: QA_RENDER_HERO | `allowed` | `allowed` | PASS |
| Renderer registered: QA_RENDER_ABOUT | `registered` | `registered` | PASS |
| Data source registered: QA_RENDER_ABOUT | `registered` | `registered` | PASS |
| Renderer/data-source pair: QA_RENDER_ABOUT | `allowed` | `allowed` | PASS |
| Renderer registered: QA_RENDER_NEWS | `registered` | `registered` | PASS |
| Data source registered: QA_RENDER_NEWS | `registered` | `registered` | PASS |
| Renderer/data-source pair: QA_RENDER_NEWS | `allowed` | `allowed` | PASS |
| Hero data title after cache invalidation | `QA Render Hero Cache Invalidated` | `QA Render Hero Cache Invalidated` | PASS |
| About config marker | `QA_RENDER_CONFIG_MARKER` | `QA_RENDER_CONFIG_MARKER` | PASS |
| News data shape | `array` | `array` | PASS |
| Public host under test | `qa-render-contract.local.test` | `qa-render-contract.local.test` | PASS |

## Sections

| Order | Code | Title | Renderer | Data source | Type | Config | Data |
| --- | --- | --- | --- | --- | --- | --- | --- |
| 5 | `QA_RENDER_TEMPLATE_FALLBACK` | QA Template Fallback | `default_section` | `custom` | `default` | no | no |
| 10 | `QA_RENDER_HERO` | QA Render Hero | `hero_slider` | `hero` | `default` | no | yes |
| 20 | `QA_RENDER_ABOUT` | QA Render Contract Section | `about_block` | `custom` | `html_block` | yes | yes |
| 30 | `QA_RENDER_NEWS` | QA Render News | `news_grid` | `berita` | `default` | yes | yes |

## Browser

URL: `http://localhost:3005/qa-render-contract.local.test`
Final path: `/qa-render-contract.local.test`
Screenshot: `E:\Web\skpd-multi-tenant\skpd-multi-tenant-api\Docs\qa\screenshots\public-render-config-qa-render-contract.png`
Missing text: -
Result: PASS
