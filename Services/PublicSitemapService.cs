using MySqlConnector;
using skpd_multi_tenant_api.Models;

namespace skpd_multi_tenant_api.Services;

public interface IPublicSitemapService
{
    Task<PublicSitemapResponse?> GetByHostAsync(string host, CancellationToken ct = default);
}

public sealed class PublicSitemapRequiresIndexException(long totalUrls)
    : InvalidOperationException("Sitemap URL count requires sitemap index.")
{
    public long TotalUrls { get; } = totalUrls;
}

public sealed class PublicSitemapService(IMySqlConnectionFactory connectionFactory) : IPublicSitemapService
{
    public const int MaxSingleSitemapUrls = 50_000;

    public async Task<PublicSitemapResponse?> GetByHostAsync(string host, CancellationToken ct = default)
    {
        if (!HostNormalizer.TryNormalize(host, out var normalizedHost))
            return null;

        await using var connection = await connectionFactory.CreateOpenConnectionAsync(ct);
        var tenant = await GetTenantAsync(connection, normalizedHost, ct);
        if (tenant is null)
            return null;

        var berita = await GetItemsAsync(
            connection,
            tenant.Id,
            """
            SELECT slug,
                   COALESCE(updated_at, published_at) AS last_modified
            FROM berita
            WHERE skpd_id = @skpdId
              AND status = 'published'
              AND deleted_at IS NULL
              AND slug IS NOT NULL
              AND TRIM(slug) <> ''
            ORDER BY slug ASC, id ASC
            """,
            ct);

        var pages = await GetItemsAsync(
            connection,
            tenant.Id,
            """
            SELECT slug,
                   COALESCE(updated_at, created_at) AS last_modified
            FROM pages
            WHERE skpd_id = @skpdId
              AND status = 'published'
              AND deleted_at IS NULL
              AND slug IS NOT NULL
              AND TRIM(slug) <> ''
            ORDER BY slug ASC, id ASC
            """,
            ct);

        return BuildResponse(tenant.Domain, tenant.UpdatedAt, berita, pages, MaxSingleSitemapUrls);
    }

    public static PublicSitemapResponse BuildResponse(
        string domain,
        DateTime? tenantUpdatedAt,
        IReadOnlyList<PublicSitemapItemDto> berita,
        IReadOnlyList<PublicSitemapItemDto> pages,
        int maxUrls = MaxSingleSitemapUrls)
    {
        var totalUrls = 2L + berita.Count + pages.Count;
        if (totalUrls > maxUrls)
            throw new PublicSitemapRequiresIndexException(totalUrls);

        return new PublicSitemapResponse
        {
            Tenant = new PublicSitemapTenantDto
            {
                Domain = domain,
                UpdatedAt = NormalizeUtc(tenantUpdatedAt)
            },
            Berita = berita,
            Pages = pages,
            TotalUrls = totalUrls
        };
    }

    private static async Task<PublicSitemapTenantRow?> GetTenantAsync(
        MySqlConnection connection,
        string host,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, domain, updated_at
            FROM skpd
            WHERE domain = @host
              AND is_active = 1
              AND deleted_at IS NULL
            LIMIT 1
            """;
        command.Parameters.AddWithValue("@host", host);

        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return null;

        return new PublicSitemapTenantRow(
            reader.GetInt32("id"),
            reader.GetString("domain"),
            GetNullableDateTime(reader, "updated_at"));
    }

    private static async Task<IReadOnlyList<PublicSitemapItemDto>> GetItemsAsync(
        MySqlConnection connection,
        int skpdId,
        string sql,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("@skpdId", skpdId);

        var items = new List<PublicSitemapItemDto>();
        var seenSlugs = new HashSet<string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var slug = reader.GetString("slug").Trim();
            if (slug.Length == 0 || !seenSlugs.Add(slug))
                continue;

            items.Add(new PublicSitemapItemDto
            {
                Slug = slug,
                LastModified = NormalizeUtc(GetNullableDateTime(reader, "last_modified"))
            });
        }

        return items;
    }

    private static DateTime? GetNullableDateTime(MySqlDataReader reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? null : reader.GetDateTime(ordinal);
    }

    private static DateTime? NormalizeUtc(DateTime? value)
    {
        if (!value.HasValue)
            return null;

        return value.Value.Kind switch
        {
            DateTimeKind.Utc => value.Value,
            DateTimeKind.Local => value.Value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value.Value, DateTimeKind.Utc)
        };
    }

    private sealed record PublicSitemapTenantRow(int Id, string Domain, DateTime? UpdatedAt);
}
