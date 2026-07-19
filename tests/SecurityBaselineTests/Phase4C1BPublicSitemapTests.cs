using System.Text.Json;
using MySqlConnector;
using skpd_multi_tenant_api.Models;
using skpd_multi_tenant_api.Services;
using Xunit;

namespace SecurityBaselineTests;

[Collection(SecurityDatabaseCollection.Name)]
public sealed class Phase4C1BPublicSitemapTests(SecurityDatabaseFixture fixture)
{
    [Fact]
    public async Task PublicSitemap_ReturnsPublishedTenantSlugsOnly()
    {
        await using var connection = await fixture.Factory.CreateOpenConnectionAsync();
        var suffix = Guid.NewGuid().ToString("N")[..10];
        var tenantDomain = $"qa-sitemap-{suffix}.merauke.go.id";
        var otherDomain = $"qa-sitemap-other-{suffix}.merauke.go.id";
        var tenantId = await InsertTenantAsync(connection, $"QSM{suffix[..6]}", $"qa-sitemap-{suffix}", tenantDomain);
        var otherTenantId = await InsertTenantAsync(connection, $"QSO{suffix[..6]}", $"qa-sitemap-other-{suffix}", otherDomain);

        try
        {
            await InsertBeritaAsync(connection, tenantId, "published-news", "published");
            await InsertBeritaAsync(connection, tenantId, "draft-news", "draft");
            await InsertBeritaAsync(connection, tenantId, "review-news", "review");
            await InsertBeritaAsync(connection, tenantId, "archived-news", "archived");
            await InsertBeritaAsync(connection, tenantId, "deleted-news", "published", deleted: true);
            await InsertBeritaAsync(connection, tenantId, "   ", "published");
            await InsertBeritaAsync(connection, otherTenantId, "cross-tenant-news", "published");

            await InsertPageAsync(connection, tenantId, "published-page", "published");
            await InsertPageAsync(connection, tenantId, "draft-page", "draft");
            await InsertPageAsync(connection, tenantId, "deleted-page", "published", deleted: true);
            await InsertPageAsync(connection, otherTenantId, "cross-tenant-page", "published");

            var service = new PublicSitemapService(fixture.Factory);
            var response = await service.GetByHostAsync($"{tenantDomain.ToUpperInvariant()}.:443");

            Assert.NotNull(response);
            Assert.Equal(tenantDomain, response.Tenant.Domain);
            Assert.Equal(4, response.TotalUrls);
            Assert.Contains(response.Berita, item => item.Slug == "published-news" && item.LastModified.HasValue);
            Assert.Contains(response.Pages, item => item.Slug == "published-page" && item.LastModified.HasValue);

            var beritaSlugs = response.Berita.Select(item => item.Slug).ToArray();
            Assert.DoesNotContain("draft-news", beritaSlugs);
            Assert.DoesNotContain("review-news", beritaSlugs);
            Assert.DoesNotContain("archived-news", beritaSlugs);
            Assert.DoesNotContain("deleted-news", beritaSlugs);
            Assert.DoesNotContain("cross-tenant-news", beritaSlugs);
            Assert.DoesNotContain(beritaSlugs, string.IsNullOrWhiteSpace);

            var pageSlugs = response.Pages.Select(item => item.Slug).ToArray();
            Assert.DoesNotContain("draft-page", pageSlugs);
            Assert.DoesNotContain("deleted-page", pageSlugs);
            Assert.DoesNotContain("cross-tenant-page", pageSlugs);

            var json = JsonSerializer.Serialize(response);
            Assert.DoesNotContain("content", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("thumbnail", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("author", json, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            await CleanupTenantAsync(connection, tenantId, otherTenantId);
        }
    }

    [Fact]
    public async Task PublicSitemap_RequiresExactActiveTenantHost()
    {
        await using var connection = await fixture.Factory.CreateOpenConnectionAsync();
        var suffix = Guid.NewGuid().ToString("N")[..10];
        var activeDomain = $"qa-active-sitemap-{suffix}.merauke.go.id";
        var inactiveDomain = $"qa-inactive-sitemap-{suffix}.merauke.go.id";
        var deletedDomain = $"qa-deleted-sitemap-{suffix}.merauke.go.id";
        var activeId = await InsertTenantAsync(connection, $"QAS{suffix[..6]}", $"qa-active-sitemap-{suffix}", activeDomain);
        var inactiveId = await InsertTenantAsync(connection, $"QIS{suffix[..6]}", $"qa-inactive-sitemap-{suffix}", inactiveDomain, active: false);
        var deletedId = await InsertTenantAsync(connection, $"QDS{suffix[..6]}", $"qa-deleted-sitemap-{suffix}", deletedDomain, deleted: true);

        try
        {
            var service = new PublicSitemapService(fixture.Factory);

            Assert.NotNull(await service.GetByHostAsync(activeDomain));
            Assert.Null(await service.GetByHostAsync($"qa-active-sitemap-{suffix}"));
            Assert.Null(await service.GetByHostAsync($"{activeDomain}.evil.test"));
            Assert.Null(await service.GetByHostAsync("unknown-sitemap.merauke.go.id"));
            Assert.Null(await service.GetByHostAsync(inactiveDomain));
            Assert.Null(await service.GetByHostAsync(deletedDomain));
        }
        finally
        {
            await CleanupTenantAsync(connection, activeId, inactiveId, deletedId);
        }
    }

    [Fact]
    public void PublicSitemap_CountGuardRequiresIndex()
    {
        var berita = Enumerable
            .Range(1, PublicSitemapService.MaxSingleSitemapUrls - 1)
            .Select(i => new PublicSitemapItemDto { Slug = $"news-{i}" })
            .ToArray();

        var ex = Assert.Throws<PublicSitemapRequiresIndexException>(() =>
            PublicSitemapService.BuildResponse("qa.merauke.go.id", null, berita, []));

        Assert.Equal(PublicSitemapService.MaxSingleSitemapUrls + 1L, ex.TotalUrls);
    }

    private static async Task<int> InsertTenantAsync(
        MySqlConnection connection,
        string code,
        string slug,
        string domain,
        bool active = true,
        bool deleted = false)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO skpd (kode, nama, slug, domain, is_active, deleted_at)
            VALUES (@code, @name, @slug, @domain, @active,
                    CASE WHEN @deleted = 1 THEN UTC_TIMESTAMP() ELSE NULL END);
            SELECT LAST_INSERT_ID();
            """;
        command.Parameters.AddWithValue("@code", code);
        command.Parameters.AddWithValue("@name", $"QA Sitemap {slug}");
        command.Parameters.AddWithValue("@slug", slug);
        command.Parameters.AddWithValue("@domain", domain);
        command.Parameters.AddWithValue("@active", active ? 1 : 0);
        command.Parameters.AddWithValue("@deleted", deleted ? 1 : 0);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private async Task InsertBeritaAsync(
        MySqlConnection connection,
        int skpdId,
        string slug,
        string status,
        bool deleted = false)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO berita (skpd_id, title, slug, content, status, published_at, updated_at, created_by, deleted_at)
            VALUES (@skpdId, @title, @slug, '<p>QA sitemap</p>', @status,
                    CASE WHEN @status = 'published' THEN UTC_TIMESTAMP() ELSE NULL END,
                    UTC_TIMESTAMP(),
                    @userId,
                    CASE WHEN @deleted = 1 THEN UTC_TIMESTAMP() ELSE NULL END);
            """;
        command.Parameters.AddWithValue("@skpdId", skpdId);
        command.Parameters.AddWithValue("@title", $"QA {slug}");
        command.Parameters.AddWithValue("@slug", slug);
        command.Parameters.AddWithValue("@status", status);
        command.Parameters.AddWithValue("@userId", fixture.UserId);
        command.Parameters.AddWithValue("@deleted", deleted ? 1 : 0);
        await command.ExecuteNonQueryAsync();
    }

    private async Task InsertPageAsync(
        MySqlConnection connection,
        int skpdId,
        string slug,
        string status,
        bool deleted = false)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO pages (skpd_id, title, slug, content, status, created_by, created_at, updated_at, deleted_at)
            VALUES (@skpdId, @title, @slug, '<p>QA sitemap page</p>', @status, @userId,
                    UTC_TIMESTAMP(), UTC_TIMESTAMP(),
                    CASE WHEN @deleted = 1 THEN UTC_TIMESTAMP() ELSE NULL END);
            """;
        command.Parameters.AddWithValue("@skpdId", skpdId);
        command.Parameters.AddWithValue("@title", $"QA {slug}");
        command.Parameters.AddWithValue("@slug", slug);
        command.Parameters.AddWithValue("@status", status);
        command.Parameters.AddWithValue("@userId", fixture.UserId);
        command.Parameters.AddWithValue("@deleted", deleted ? 1 : 0);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task CleanupTenantAsync(MySqlConnection connection, params int[] skpdIds)
    {
        foreach (var sql in new[]
                 {
                     "DELETE FROM pages WHERE skpd_id IN (@a, @b, @c)",
                     "DELETE FROM berita WHERE skpd_id IN (@a, @b, @c)",
                     "DELETE FROM skpd WHERE id IN (@a, @b, @c)"
                 })
        {
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.Parameters.AddWithValue("@a", skpdIds.ElementAtOrDefault(0));
            command.Parameters.AddWithValue("@b", skpdIds.ElementAtOrDefault(1));
            command.Parameters.AddWithValue("@c", skpdIds.ElementAtOrDefault(2));
            await command.ExecuteNonQueryAsync();
        }
    }
}
