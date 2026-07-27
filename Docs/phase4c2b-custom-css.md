# FASE 4C.2B Custom CSS Pilot

Safe theme fields use `PUT /api/v1/skpd-templates/theme` and require
`manage_skpd_templates`. The payload never contains `customCss` and cannot
change active CSS metadata. The legacy theme endpoint rejects any payload that
contains `customCss`, including `null`, with
`custom_css_separate_endpoint_required`.

Raw CSS requires `manage_custom_css` or `manage_all` and uses:

- `POST /api/v1/skpd-templates/custom-css/validate`
- `GET /api/v1/skpd-templates/custom-css`
- `PUT /api/v1/skpd-templates/custom-css`
- `GET /api/v1/skpd-templates/custom-css/revisions`
- `POST /api/v1/skpd-templates/custom-css/rollback/{revisionId}`

The backend uses ExCSS 4.3.2 plus a strict structural preflight. Input is
limited to 10 KB, 80 rules, 160 selectors, 300 declarations, nesting depth 2,
selector length 180, and value length 240. Only `@media` and `@supports` are
accepted. URLs, global selectors, `!important`, custom properties, unknown
properties, takeover layout properties, animation, transition, and external
resource functions are rejected.

Every accepted selector is compiled below `[data-tenant-public-root]`.
Compiled CSS is reparsed and SHA-256 hashed before publication. Public
render-config exposes only compiled CSS, version, and hash. Source CSS and
revision history remain protected.

Publish and rollback lock the active template row, create immutable revisions,
and increment the version. Rollback recompiles source under the current policy
and creates a new revision. Identical compiled hashes return `no_change` and do
not invalidate caches.

Deployment order:

1. Create and verify a private full database backup.
2. Apply `003_phase_4c2b_custom_css.sql` on Development/QA. `ALGORITHM=INSTANT` must succeed without fallback; MySQL 8.0.44 rejects an explicit `LOCK` clause with this algorithm.
3. Deploy backend.
4. Run the legacy import tool with no `--apply`.
5. Apply only when dry-run succeeds and the explicit import environment guard is set.
6. Deploy frontend and run authorization, public render, cache, and visual smoke.

Rollback requires application rollback first, restoration of legacy
`custom_css` from the private backup, then the rollback SQL. Production schema
migration, iframe preview, versioned CSS assets, public CSP hardening, and a
rich editor remain future work.
