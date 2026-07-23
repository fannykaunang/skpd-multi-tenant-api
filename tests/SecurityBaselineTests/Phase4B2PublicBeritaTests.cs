using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MySqlConnector;
using skpd_multi_tenant_api.Models;
using skpd_multi_tenant_api.Options;
using skpd_multi_tenant_api.Services;
using Xunit;

namespace SecurityBaselineTests;

[Collection(SecurityDatabaseCollection.Name)]
public sealed class Phase4B2PublicBeritaTests(SecurityDatabaseFixture fixture)
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    [Theory]
    [InlineData("0", null, "page")]
    [InlineData("-1", null, "page")]
    [InlineData("abc", null, "page")]
    [InlineData(null, "0", "pageSize")]
    [InlineData(null, "-1", "pageSize")]
    [InlineData(null, "101", "pageSize")]
    [InlineData(null, "abc", "pageSize")]
    public void PublicBeritaPaginationValidator_RejectsInvalidValues(
        string? page,
        string? pageSize,
        string expectedKey)
    {
        var valid = PublicBeritaPaginationValidator.TryValidate(
            page,
            pageSize,
            out _,
            out var error);

        Assert.False(valid);
        Assert.NotNull(error);
        Assert.Equal("invalid_pagination", error.Code);
        Assert.Contains(expectedKey, error.Errors.Keys);
    }

    [Fact]
    public void PublicBeritaPaginationValidator_UsesDocumentedDefaults()
    {
        var valid = PublicBeritaPaginationValidator.TryValidate(
            null,
            null,
            out var options,
            out var error);

        Assert.True(valid);
        Assert.Null(error);
        Assert.Equal(1, options.Page);
        Assert.Equal(12, options.PageSize);
    }

    [Fact]
    public async Task PublicBeritaPaged_ReturnsMetadataLightweightDtoAndStableTenantScopedOrder()
    {
        var service = new BeritaService(fixture.Factory, fixture.MediaUrlPolicy);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var categorySlug = $"qa-news-{suffix}";
        var beritaIds = new List<long>();
        var categoryIds = new List<int>();

        await using var connection = await fixture.Factory.CreateOpenConnectionAsync();
        try
        {
            var categoryId = await InsertCategoryAsync(connection, fixture.TenantAId, categorySlug);
            var crossCategoryId = await InsertCategoryAsync(connection, fixture.TenantBId, categorySlug);
            categoryIds.AddRange([categoryId, crossCategoryId]);

            var samePublishedAt = new DateTime(2026, 7, 19, 10, 0, 0, DateTimeKind.Utc);
            var first = await InsertBeritaAsync(
                connection,
                fixture.TenantAId,
                fixture.UserId,
                categoryId,
                $"qa-first-{suffix}",
                "published",
                samePublishedAt);
            var second = await InsertBeritaAsync(
                connection,
                fixture.TenantAId,
                fixture.UserId,
                categoryId,
                $"qa-second-{suffix}",
                "published",
                samePublishedAt);
            var legacyNullPublishedAt = await InsertBeritaAsync(
                connection,
                fixture.TenantAId,
                fixture.UserId,
                categoryId,
                $"qa-null-published-{suffix}",
                "published",
                null);
            beritaIds.AddRange([first, second, legacyNullPublishedAt]);

            beritaIds.Add(await InsertBeritaAsync(connection, fixture.TenantAId, fixture.UserId, categoryId, $"qa-draft-{suffix}", "draft", null));
            beritaIds.Add(await InsertBeritaAsync(connection, fixture.TenantAId, fixture.UserId, categoryId, $"qa-review-{suffix}", "review", null));
            beritaIds.Add(await InsertBeritaAsync(connection, fixture.TenantAId, fixture.UserId, categoryId, $"qa-archived-{suffix}", "archived", null));
            beritaIds.Add(await InsertBeritaAsync(connection, fixture.TenantBId, fixture.UserId, crossCategoryId, $"qa-cross-{suffix}", "published", samePublishedAt));
            beritaIds.Add(await InsertBeritaAsync(connection, fixture.TenantAId, fixture.UserId, categoryId, $"qa-deleted-{suffix}", "published", samePublishedAt, deleted: true));

            var page1 = await service.GetPublishedPagedAsync(fixture.TenantAId, 1, 2, categorySlug);
            var page2 = await service.GetPublishedPagedAsync(fixture.TenantAId, 2, 2, categorySlug);
            var overPage = await service.GetPublishedPagedAsync(fixture.TenantAId, 9, 2, categorySlug);
            var maxPageSize = await service.GetPublishedPagedAsync(fixture.TenantAId, 1, 100, categorySlug);
            var unknownCategory = await service.GetPublishedPagedAsync(fixture.TenantAId, 1, 2, $"missing-{suffix}");

            Assert.NotNull(page1);
            Assert.Equal(3, page1.TotalItems);
            Assert.Equal(2, page1.TotalPages);
            Assert.Equal(1, page1.Page);
            Assert.Equal(2, page1.PageSize);
            Assert.False(page1.HasPrevious);
            Assert.True(page1.HasNext);
            Assert.Equal([second, first], page1.Items.Select(item => item.Id).ToArray());
            Assert.All(page1.Items, item =>
            {
                Assert.False(string.IsNullOrWhiteSpace(item.Title));
                Assert.False(string.IsNullOrWhiteSpace(item.Slug));
                Assert.Equal($"QA Category {categorySlug}", item.CategoryName);
            });

            Assert.NotNull(page2);
            Assert.Equal([legacyNullPublishedAt], page2.Items.Select(item => item.Id).ToArray());
            Assert.True(page2.HasPrevious);
            Assert.False(page2.HasNext);

            Assert.NotNull(overPage);
            Assert.Empty(overPage.Items);
            Assert.Equal(9, overPage.Page);
            Assert.Equal(3, overPage.TotalItems);
            Assert.Equal(2, overPage.TotalPages);
            Assert.True(overPage.HasPrevious);
            Assert.False(overPage.HasNext);

            Assert.NotNull(maxPageSize);
            Assert.Equal(100, maxPageSize.PageSize);
            Assert.Null(unknownCategory);

            var json = JsonSerializer.Serialize(page1, WebJson);
            Assert.DoesNotContain("\"content\"", json);
            Assert.DoesNotContain("\"galeri\"", json);
            Assert.DoesNotContain("\"createdBy\"", json);
            Assert.DoesNotContain("\"createdByName\"", json);
            Assert.DoesNotContain("\"status\"", json);
        }
        finally
        {
            await DeleteBeritaAsync(connection, beritaIds);
            await DeleteCategoriesAsync(connection, categoryIds);
        }
    }

    [Fact]
    public async Task LegacyPublicBeritaArray_RemainsPublishedTenantScopedAndDetailRemainsFull()
    {
        var service = new BeritaService(fixture.Factory, fixture.MediaUrlPolicy);

        var legacyItems = await service.GetPublishedAsync(fixture.TenantAId, null, 1, 20);
        var detail = await service.GetPublishedBySlugAsync(fixture.PublishedSlug, fixture.TenantAId);
        var draft = await service.GetPublishedBySlugAsync(fixture.DraftSlug, fixture.TenantAId);
        var crossTenant = await service.GetPublishedBySlugAsync(fixture.PublishedSlug, fixture.TenantBId);

        Assert.Contains(legacyItems, item => item.Id == fixture.PublishedBeritaId);
        Assert.DoesNotContain(legacyItems, item => item.Id == fixture.DraftBeritaId);
        Assert.NotNull(detail);
        Assert.Equal("<p>QA</p>", detail.Content);
        Assert.Null(draft);
        Assert.Null(crossTenant);
    }

    [Fact]
    public async Task RenderConfigNews_UsesLightweightCardDto()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var sectionCode = $"qa_news_{suffix}";
        var beritaIds = new List<long>();
        var templateId = 0;

        await using var connection = await fixture.Factory.CreateOpenConnectionAsync();
        try
        {
            beritaIds.Add(await InsertBeritaAsync(
                connection,
                fixture.TenantAId,
                fixture.UserId,
                null,
                $"qa-render-news-{suffix}",
                "published",
                new DateTime(2026, 7, 19, 11, 0, 0, DateTimeKind.Utc)));
            templateId = await InsertTemplateAsync(connection, $"qa-news-template-{suffix}");
            await InsertSkpdTemplateAsync(connection, fixture.TenantAId, templateId);
            await InsertSectionDefinitionAsync(connection, sectionCode, defaultLimit: 5);
            await InsertTemplateSectionAsync(connection, templateId, sectionCode);

            var config = await CreateRenderConfigService().GetByHostAsync(fixture.TenantADomain);
            var news = Assert.Single(config!.Sections, section => section.SectionCode == sectionCode);
            var cards = Assert.IsType<List<PublicBeritaCardDto>>(news.Data);

            Assert.NotEmpty(cards);
            var json = JsonSerializer.Serialize(cards, WebJson);
            Assert.DoesNotContain("\"content\"", json);
            Assert.DoesNotContain("\"galeri\"", json);
            Assert.DoesNotContain("\"createdBy\"", json);
            Assert.DoesNotContain("\"createdByName\"", json);
            Assert.DoesNotContain("\"status\"", json);
        }
        finally
        {
            await DeleteBeritaAsync(connection, beritaIds);
            if (templateId > 0)
                await CleanupTemplateAsync(connection, templateId, sectionCode);
        }
    }

    private IPublicRenderConfigService CreateRenderConfigService()
    {
        var cache = new PublicRenderConfigCache(
            new MemoryCache(new MemoryCacheOptions()),
            NullLogger<PublicRenderConfigCache>.Instance);
        var resolver = new TenantResolver(
            fixture.Factory,
            Options.Create(new TenantResolutionOptions()),
            new TestHostEnvironment(Environments.Production));
        return new PublicRenderConfigService(fixture.Factory, cache, resolver, fixture.MediaUrlPolicy);
    }

    private static async Task<int> InsertCategoryAsync(MySqlConnection connection, int skpdId, string slug)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO categories (skpd_id, name, slug)
            VALUES (@skpdId, @name, @slug);
            SELECT LAST_INSERT_ID();
            """;
        command.Parameters.AddWithValue("@skpdId", skpdId);
        command.Parameters.AddWithValue("@name", $"QA Category {slug}");
        command.Parameters.AddWithValue("@slug", slug);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private static async Task<long> InsertBeritaAsync(
        MySqlConnection connection,
        int skpdId,
        long userId,
        int? categoryId,
        string slug,
        string status,
        DateTime? publishedAt,
        bool deleted = false)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO berita
                (skpd_id, category_id, title, slug, excerpt, content, thumbnail_url,
                 status, published_at, created_by, deleted_at)
            VALUES
                (@skpdId, @categoryId, @title, @slug, @excerpt, @content, @thumbnailUrl,
                 @status, @publishedAt, @createdBy,
                 CASE WHEN @deleted = 1 THEN UTC_TIMESTAMP() ELSE NULL END);
            SELECT LAST_INSERT_ID();
            """;
        command.Parameters.AddWithValue("@skpdId", skpdId);
        command.Parameters.AddWithValue("@categoryId", categoryId.HasValue ? categoryId.Value : DBNull.Value);
        command.Parameters.AddWithValue("@title", $"QA {slug}");
        command.Parameters.AddWithValue("@slug", slug);
        command.Parameters.AddWithValue("@excerpt", $"Excerpt {slug}");
        command.Parameters.AddWithValue("@content", $"<p>Content {slug}</p>");
        command.Parameters.AddWithValue("@thumbnailUrl", $"/uploads/{slug}.jpg");
        command.Parameters.AddWithValue("@status", status);
        command.Parameters.AddWithValue("@publishedAt", publishedAt.HasValue ? publishedAt.Value : DBNull.Value);
        command.Parameters.AddWithValue("@createdBy", userId);
        command.Parameters.AddWithValue("@deleted", deleted ? 1 : 0);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static async Task<int> InsertTemplateAsync(MySqlConnection connection, string code)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO templates (name, code, is_active, created_at)
            VALUES (@name, @code, 1, UTC_TIMESTAMP());
            SELECT LAST_INSERT_ID();
            """;
        command.Parameters.AddWithValue("@name", $"QA {code}");
        command.Parameters.AddWithValue("@code", code);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private static async Task InsertSkpdTemplateAsync(MySqlConnection connection, int skpdId, int templateId)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO skpd_templates (skpd_id, template_id, created_at)
            VALUES (@skpdId, @templateId, UTC_TIMESTAMP())
            ON DUPLICATE KEY UPDATE template_id = @templateId, updated_at = UTC_TIMESTAMP()
            """;
        command.Parameters.AddWithValue("@skpdId", skpdId);
        command.Parameters.AddWithValue("@templateId", templateId);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task InsertSectionDefinitionAsync(
        MySqlConnection connection,
        string sectionCode,
        int defaultLimit)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO section_definitions
                (section_code, display_name, renderer_key, data_source_key, default_limit, is_active, created_at)
            VALUES
                (@sectionCode, @displayName, 'news_grid', 'berita', @defaultLimit, 1, UTC_TIMESTAMP())
            """;
        command.Parameters.AddWithValue("@sectionCode", sectionCode);
        command.Parameters.AddWithValue("@displayName", $"QA {sectionCode}");
        command.Parameters.AddWithValue("@defaultLimit", defaultLimit);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task InsertTemplateSectionAsync(MySqlConnection connection, int templateId, string sectionCode)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO template_sections
                (template_id, section_code, default_order)
            VALUES
                (@templateId, @sectionCode, 1)
            """;
        command.Parameters.AddWithValue("@templateId", templateId);
        command.Parameters.AddWithValue("@sectionCode", sectionCode);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task DeleteBeritaAsync(MySqlConnection connection, IEnumerable<long> ids)
    {
        foreach (var id in ids)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM berita WHERE id = @id";
            command.Parameters.AddWithValue("@id", id);
            await command.ExecuteNonQueryAsync();
        }
    }

    private static async Task DeleteCategoriesAsync(MySqlConnection connection, IEnumerable<int> ids)
    {
        foreach (var id in ids)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM categories WHERE id = @id";
            command.Parameters.AddWithValue("@id", id);
            await command.ExecuteNonQueryAsync();
        }
    }

    private static async Task CleanupTemplateAsync(MySqlConnection connection, int templateId, string sectionCode)
    {
        var commands = new[]
        {
            "DELETE FROM template_sections WHERE template_id = @templateId",
            "DELETE FROM skpd_templates WHERE template_id = @templateId",
            "DELETE FROM templates WHERE id = @templateId",
            "DELETE FROM section_definitions WHERE section_code = @sectionCode"
        };

        foreach (var sql in commands)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.Parameters.AddWithValue("@templateId", templateId);
            command.Parameters.AddWithValue("@sectionCode", sectionCode);
            await command.ExecuteNonQueryAsync();
        }
    }

    private sealed class TestHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "SecurityBaselineTests";
        public string ContentRootPath { get; set; } = Directory.GetCurrentDirectory();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
