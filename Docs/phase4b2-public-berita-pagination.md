# FASE 4B.2 - Public Berita Pagination

## Canonical Endpoint

Gunakan endpoint additive:

```http
GET /api/v1/public/berita/paged?host={exact-host}&page=1&pageSize=12
GET /api/v1/public/berita/paged?host={exact-host}&page=1&pageSize=12&categorySlug=kegiatan
```

Response:

```json
{
  "items": [
    {
      "id": 10,
      "title": "Judul berita",
      "slug": "judul-berita",
      "excerpt": "Ringkasan",
      "thumbnailUrl": "/uploads/berita.jpg",
      "categoryName": "Kegiatan",
      "publishedAt": "2026-07-19T10:00:00"
    }
  ],
  "page": 1,
  "pageSize": 12,
  "totalItems": 125,
  "totalPages": 11,
  "hasPrevious": false,
  "hasNext": true
}
```

## Validation

- `page` default `1`, minimum `1`.
- `pageSize` default `12`, minimum `1`, maksimum `100`.
- Nilai non-integer, nol, negatif, atau `pageSize > 100` menghasilkan `400 invalid_pagination`.
- Page melebihi `totalPages` tetap `200`, `items: []`, dan metadata total tetap benar.

## Legacy Compatibility

Endpoint berikut tetap tersedia sementara dan tetap mengembalikan array:

```http
GET /api/v1/public/berita
GET /api/v1/public/berita/category/{categorySlug}
```

Keduanya deprecated untuk consumer baru. Frontend tenant aktif memakai `/api/v1/public/berita/paged`.

## Data Contract

Public list dan render-config news section memakai DTO ringan:

- `id`
- `title`
- `slug`
- `excerpt`
- `thumbnailUrl`
- `categoryName`
- `publishedAt`

Field berat seperti `content`, `galeri`, `createdBy`, `createdByName`, `status`, `createdAt`, dan `updatedAt` tidak dikirim pada list/homepage card. Detail berita tetap memakai DTO lengkap existing.

## Sorting

Audit data menemukan masih ada published row aktif dengan `published_at IS NULL`, jadi sorting public memakai fallback null-safe:

```sql
ORDER BY
  (b.published_at IS NULL) ASC,
  b.published_at DESC,
  b.created_at DESC,
  b.id DESC
```

## Cache

Next.js tetap memakai tag tenant broad:

- `tenant:{hostname}:berita`
- `tenant:{hostname}:render-config`

Mutation admin berita harus memicu revalidation frontend yang mencakup homepage tenant dan `/tenant-site/{hostname}/berita`.

## Deployment Order

1. Deploy backend dengan endpoint `/api/v1/public/berita/paged`.
2. Smoke test endpoint baru.
3. Deploy frontend yang memakai endpoint paged.
4. Jalankan browser smoke dan public render-config smoke.
5. Endpoint array legacy tetap tersedia.
6. Removal endpoint legacy hanya boleh dilakukan pada release terpisah.

## FASE 4D Index Candidate

Tidak ada SQL migration pada FASE 4B.2. Kandidat index setelah EXPLAIN dan approval:

```sql
berita(skpd_id, status, deleted_at, published_at, id)
```
