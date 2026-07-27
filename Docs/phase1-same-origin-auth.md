# FASE 1 - Same-Origin Browser Authentication

## Environment contract

Production backend:

```text
ASPNETCORE_ENVIRONMENT=Production
MAIN_ORIGIN=https://merauke.go.id
AllowedHosts=merauke.go.id;api.merauke.go.id
Cors__AllowedOrigins__0=https://merauke.go.id
ReverseProxy__KnownProxies__0=<IP_REVERSE_PROXY>
Jwt__ExpiryMinutes=15
Jwt__RefreshTokenExpiryDays=7
RefreshTokens__PlaintextCompatibilityCutoffUtc=2026-07-19T00:00:00Z
Otp__ExpiryMinutes=5
Otp__MaxAttempts=5
Otp__HashKey=<SECRET_MINIMUM_32_CHARACTERS>
```

Production Next.js server:

```text
MAIN_ORIGIN=https://merauke.go.id
API_ORIGIN=https://api.merauke.go.id
MAIN_HOSTNAME=merauke.go.id
```

`API_ORIGIN` dan credential internal tidak boleh diberi prefix `NEXT_PUBLIC_`. Browser client selalu memakai relative `/api/v1`.

Development defaults:

```text
MAIN_ORIGIN=http://localhost:3005
API_ORIGIN=http://localhost:5102
```

Next.js development rewrite meneruskan `/api/v1/**` ke `API_ORIGIN`. Production tidak memakai Next.js Route Handler atau rewrite untuk API. `BROWSER_API_BASE` adalah key lama yang tidak digunakan; browser selalu memakai relative `/api/v1`.

## Cookie contract

| Cookie | Production name | Path | HttpOnly | Secure | SameSite | Domain |
| --- | --- | --- | --- | --- | --- | --- |
| Access | `__Secure-skpd-access` | `/` | yes | yes | Lax | omitted |
| Refresh | `__Secure-skpd-refresh` | `/api/v1/auth` | yes | yes | Lax | omitted |
| Antiforgery | `__Host-skpd-csrf` | `/` | yes | yes | Lax | omitted |

Development memakai nama tanpa prefix: `skpd-access`, `skpd-refresh`, dan `skpd-csrf`. Access token berlaku 15 menit; refresh token tetap 7 hari.

Refresh token baru disimpan sebagai `sha256:<hex>` pada kolom `refresh_tokens.token`. Plaintext lama hanya diterima sebelum cutoff UTC `2026-07-19T00:00:00Z`; startup menulis warning tanpa nilai token selama compatibility masih aktif. Setelah cutoff, query tidak lagi memasukkan plaintext fallback.

## CSRF contract

1. Browser mengambil `GET /api/v1/auth/csrf`.
2. Response mengirim request token dalam JSON dan antiforgery cookie HttpOnly.
3. Semua `POST`, `PUT`, `PATCH`, dan `DELETE` browser mengirim `X-CSRF-TOKEN`.
4. Backend memvalidasi exact `MAIN_ORIGIN` dan antiforgery token.
5. Request dengan valid `Authorization: Bearer` tidak memerlukan CSRF dan tidak membaca token query string.

## Nginx production

```nginx
server {
    listen 443 ssl http2;
    server_name merauke.go.id;

    location ^~ /api/v1/ {
        proxy_pass http://127.0.0.1:5102;
        proxy_http_version 1.1;
        proxy_set_header Host $host;
        proxy_set_header X-Forwarded-Host $host;
        proxy_set_header X-Forwarded-Proto $scheme;
        proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
        proxy_set_header Connection "";
        proxy_cache off;
        proxy_connect_timeout 5s;
        proxy_send_timeout 60s;
        proxy_read_timeout 60s;
        client_max_body_size 25m;
    }

    location / {
        proxy_pass http://127.0.0.1:3005;
        proxy_http_version 1.1;
        proxy_set_header Host $host;
        proxy_set_header X-Forwarded-Host $host;
        proxy_set_header X-Forwarded-Proto $scheme;
        proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
        proxy_set_header X-Original-URI $request_uri;
        proxy_set_header Connection "";
    }
}
```

Backend harus bind ke loopback atau private network dan port internalnya diblokir dari internet. Tidak ada header WebSocket karena aplikasi belum membutuhkannya. Nginx tidak boleh menghapus `Set-Cookie`.

Nginx wajib menetapkan `X-Original-URI` dari `$request_uri`; jangan meneruskan nilai header bernama sama dari client. Sample final berada di `Docs/security/nginx-main-origin.conf`. Next.js tetap memvalidasi nilainya melalui allowlist return URL sebelum redirect.

## OTP contract

- Challenge berlaku 5 menit dan challenge baru menonaktifkan challenge lama.
- Kode disimpan sebagai HMAC-SHA256 menggunakan `Otp__HashKey`, bukan plaintext.
- Maksimal lima kesalahan per challenge.
- Verifikasi memakai row lock dan fixed-time comparison; challenge sukses hanya dapat dikonsumsi sekali.
- Login dan verify OTP dibatasi 10 request per menit per IP pada endpoint, ditambah audit/rate check database yang sudah ada.
- Migration `Docs/sql/002_phase_1_5_otp_security.sql` harus diterapkan sebelum build API FASE 1.5 dijalankan.

## Full-page recovery

Saat `/auth/me` mengembalikan 401, protected layout mengarahkan browser ke `/auth/session-refresh`. Halaman internal tersebut mengambil CSRF token dan melakukan satu POST refresh. Marker return URL satu kali memutus loop: kegagalan kedua menuju login, sedangkan sesi yang pulih dibersihkan kembali ke URL dashboard semula.

## Endpoint contract

- `POST /auth/login`: validasi credential dan kirim OTP; tidak menerbitkan token sebelum OTP.
- `POST /auth/verify-otp`: menyelesaikan login, menetapkan cookie, dan hanya mengembalikan metadata sesi.
- `GET /auth/me`: user minimal (`id`, `username`, `skpdId`, `roles`, `permissions`) dengan `no-store`.
- `POST /auth/refresh`: atomic rotation, cookie baru, dan `no-store`.
- `POST /auth/logout`: revoke bila token masih aktif, hapus cookie, idempotent, dan `no-store`.

Bearer token yang sudah dimiliki client non-browser tetap diterima dan diprioritaskan atas cookie. Sistem belum memiliki confidential-client token issuance; refresh token tidak akan diekspos ke endpoint browser untuk meniru kontrak tersebut.
