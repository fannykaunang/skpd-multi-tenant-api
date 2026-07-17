# Section Contract Role QA Matrix

Tool QA untuk kontrak permission section ada di:

```powershell
dotnet run --project tools\SectionContractRoleQa\SectionContractRoleQa.csproj
```

Untuk menjalankan matrix API sekaligus browser smoke visual sidebar dan redirect:

```powershell
dotnet run --project tools\SectionContractRoleQa\SectionContractRoleQa.csproj -- --browser-smoke
```

Untuk mengunci render-config publik sampai halaman tenant:

```powershell
dotnet run --project tools\SectionContractRoleQa\SectionContractRoleQa.csproj -- --public-render-smoke
```

Untuk menjalankan QA penuh kontrak admin + halaman publik dalam satu perintah:

```powershell
dotnet run --project tools\SectionContractRoleQa\SectionContractRoleQa.csproj -- --browser-smoke --public-render-smoke
```

Prasyarat browser smoke:

- API berjalan di `http://localhost:5102/api/v1`.
- Frontend dashboard berjalan di `http://localhost:3005`.
- Chrome atau Edge tersedia di mesin lokal.

Opsi yang bisa dipakai jika port/path berbeda:

```powershell
dotnet run --project tools\SectionContractRoleQa\SectionContractRoleQa.csproj -- --browser-smoke --api-base http://localhost:5102/api/v1 --frontend-base http://localhost:3005 --chrome-path "C:\Program Files\Google\Chrome\Application\chrome.exe"
```

Opsi public render-config smoke jika host/port/path berbeda:

```powershell
dotnet run --project tools\SectionContractRoleQa\SectionContractRoleQa.csproj -- --public-render-smoke --api-base http://localhost:5102/api/v1 --frontend-base http://localhost:3005 --public-host qa-render-contract.merauke.go.id --chrome-path "C:\Program Files\Google\Chrome\Application\chrome.exe"
```

Tool ini menyiapkan tiga role dan user QA nyata di database:

- `manage_skpd_sections only`
- `manage_templates only`
- `manage_skpd_hero_settings only`

Alur pengujian:

1. Membaca koneksi database dan OTP hash key dari `.env.local` pada API repo.
2. Membuat atau memperbarui permission, role, user, dan relasi role.
3. Menanam OTP login di tabel `otp_codes`.
4. Login melalui endpoint nyata `/api/v1/auth/verify-otp`.
5. Memanggil `/api/v1/auth/me`.
6. Refresh token melalui `/api/v1/auth/refresh`.
7. Memanggil endpoint kontrak section setelah refresh:
   - `GET /section-definitions`
   - `GET /skpd-sections`
   - `GET /template-sections`
   - `GET /skpd-hero-settings`
8. Jika `--browser-smoke` dipakai, tool meluncurkan Chrome headless via CDP, memasang cookie auth nyata dari backend, membuka dashboard aktual, expand grup sidebar, lalu mengecek sidebar menu dan redirect client-side.
9. Jika `--public-render-smoke` dipakai, tool menyiapkan tenant exact-domain `qa-render-contract.merauke.go.id` beserta fixture inactive/deleted, template, section, dan hero settings deterministik. Tool memvalidasi 404 unknown/inactive/deleted, memanggil render-config exact host untuk mengisi cache, mengubah hero melalui endpoint admin nyata, memastikan renderer/data source terdaftar, lalu membuka URL host-based memakai Chrome host resolver. Browser memeriksa marker cache terbaru, canonical/OG publik, tidak adanya link `/tenant-site`, dan client navigation App Router ke `/berita`.

Catatan: tool sengaja menanam OTP langsung agar QA tidak bergantung pada SMTP. Token dan cookie tetap diterbitkan oleh endpoint auth backend.

Hasil run terakhir ditulis ke:

```text
Docs/qa/section-contract-role-matrix.latest.md
```

Hasil browser smoke ditulis ke:

```text
Docs/qa/section-contract-browser-smoke.latest.md
Docs/qa/section-contract-browser-smoke.latest.json
Docs/qa/screenshots/section-contract-*-dashboard.png
```

Hasil public render-config smoke ditulis ke:

```text
Docs/qa/public-render-config-smoke.latest.md
Docs/qa/public-render-config-smoke.latest.json
Docs/qa/screenshots/public-render-config-qa-render-contract.png
```
