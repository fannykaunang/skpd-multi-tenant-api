# Backend Security Baseline Environment

Kontrak browser same-origin, secure cookie, CSRF, dan Nginx lanjutan tersedia di `Docs/phase1-same-origin-auth.md`.

Production must provide explicit host, reverse-proxy, and CORS configuration.
Do not use wildcard values for `AllowedHosts`, CORS origins, or trusted proxies.

```text
ASPNETCORE_ENVIRONMENT=Production
AllowedHosts=merauke.go.id;api.merauke.go.id

AppCors__AllowedOrigins__0=https://merauke.go.id

ReverseProxy__KnownProxies__0=127.0.0.1
# Or use the actual private proxy network instead of a single address:
# ReverseProxy__KnownNetworks__0=10.20.0.0/24

TenantResolution__AllowDevelopmentSlugFallback=false
Jwt__ExpiryMinutes=15
```

Use the real private IP/CIDR of the Nginx or load-balancer hop. Do not list public
client networks. The API applies only one forwarded-header hop and reads the
normalized `Request.Host` after the trusted forwarded-header middleware runs.

Nginx should forward the original values explicitly:

```nginx
proxy_set_header Host $host;
proxy_set_header X-Forwarded-Host $host;
proxy_set_header X-Forwarded-Proto $scheme;
proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
```

Development defaults allow only `http://localhost:3005` and
`https://localhost:3005`, and trust loopback proxies. Optional slug fallback is
available only when both conditions are true:

```text
ASPNETCORE_ENVIRONMENT=Development
TenantResolution__AllowDevelopmentSlugFallback=true
```

Public tenant lookups still prefer exact `skpd.domain`; the fallback is intended
only for local slug hosts.
