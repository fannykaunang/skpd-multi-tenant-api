# FASE 2 - Admin Route Migration

## Canonical routes

- Panel root: `/admin` (temporary redirect to `/admin/dashboard`).
- Main dashboard: `/admin/dashboard`.
- Management modules are direct children of `/admin`, not children of the dashboard page.
- Login remains `/auth/login` and session recovery remains `/auth/session-refresh`.
- Public root, tenant routes, `/api/v1/**`, and host-based tenant resolution are unchanged.

The frontend route source of truth is `skpd-multi-tenant-web/lib/admin-routes.ts`.

## Authentication redirects

- Anonymous admin navigation uses the protected layout and preserves a validated admin `returnUrl`.
- Login without a valid `returnUrl` returns to `/admin/dashboard`.
- `/admin` and legacy `/dashboard` return URLs normalize to `/admin/dashboard`.
- Expired access with a valid refresh token returns to the requested `/admin/**` path.
- Invalid refresh returns to `/auth/login?returnUrl=<safe-admin-path>`.
- Authenticated users opening `/auth/login` are sent to `/admin/dashboard`.
- Logout continues to `/auth/login`; this phase does not change the established behavior.
- Authorization failure is distinct from login failure and returns to `/admin/dashboard?accessDenied=1` or is rejected by the backend API.

## Temporary legacy redirects

All compatibility redirects use HTTP 307. Query strings are preserved.

```text
/dashboard                         -> /admin/dashboard
/dashboard/:path*                  -> /admin/:path*
/dashboard/pengguna/:path*         -> /admin/users/:path*
/dashboard/kategori/:path*         -> /admin/categories/:path*
/dashboard/menu/:path*             -> /admin/menus/:path*
/dashboard/pengaturan/:path*       -> /admin/settings/:path*
/dashboard/notifikasi/:path*       -> /admin/notifications/:path*
/dashboard/profil/:path*           -> /admin/profile/:path*
/dashboard/skpd-sections/:path*    -> /admin/sections/:path*
/dashboard/skpd-hero/:path*        -> /admin/hero/:path*
/dashboard/skpd-hero-slides/:path* -> /admin/hero-slides/:path*
/dashboard/skpd-widgets/:path*     -> /admin/widgets/:path*
/dashboard/setting-hero-slides/:path* -> /admin/portal-hero-slides/:path*
```

The specific aliases are evaluated before the generic wildcard. Conversion to 308 must be handled in a separate phase after production stability is proven.

Historical notification rows may still contain `/dashboard/**`; the temporary redirects keep them usable. Newly created notification links use `/admin/**`.

## QA contract

The permanent browser QA verifies:

1. `/admin` and representative `/dashboard/**` redirects return 307.
2. Legacy query strings are preserved.
3. Anonymous protected routes return to login with a safe admin path.
4. Access-token recovery returns to the original admin route.
5. Role-specific sidebar, allowed routes, blocked routes, and public render-config remain correct.

No SQL migration is required for FASE 2.
