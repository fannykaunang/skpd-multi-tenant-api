using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging.Abstractions;
using MySqlConnector;
using skpd_multi_tenant_api.Models;
using skpd_multi_tenant_api.Options;
using skpd_multi_tenant_api.Services;
using Xunit;

namespace SecurityBaselineTests;

[Collection(SecurityDatabaseCollection.Name)]
public sealed class Phase4BPublicContractTests(SecurityDatabaseFixture fixture)
{
    [Fact]
    public void PublicLinkSafety_RejectsUnsafeMenuUrls()
    {
        foreach (var value in new[]
        {
            "javascript:alert(1)",
            "data:text/html,test",
            "//evil.example/path",
            "/tenant-site/example",
            "/berita\\evil"
        })
        {
            Assert.Null(PublicLinkSafety.NormalizeHref(value));
        }

        Assert.Equal("/berita", PublicLinkSafety.NormalizeHref("berita"));
        Assert.Equal("https://example.go.id/path", PublicLinkSafety.NormalizeHref("https://example.go.id/path"));
        Assert.Equal("#", PublicLinkSafety.NormalizeHref(null));
    }

    [Fact]
    public void PublicSectionContract_RejectsUnknownRendererAndDataSource()
    {
        Assert.True(PublicSectionContract.IsValidDefinition("hero_slider", "hero"));
        Assert.True(PublicSectionContract.IsValidDefinition("default_section", "custom"));
        Assert.False(PublicSectionContract.IsValidDefinition("raw_component", "custom"));
        Assert.False(PublicSectionContract.IsValidDefinition("default_section", "raw_sql"));
    }

    [Fact]
    public async Task PublicTemplateSections_RejectArbitraryAndCrossTenantTemplateIds()
    {
        var service = new TemplateSectionService(fixture.Factory);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var code = $"qa_tpl_{suffix}";
        int templateA = 0;
        int templateB = 0;

        await using var connection = await fixture.Factory.CreateOpenConnectionAsync();
        try
        {
            templateA = await InsertTemplateAsync(connection, $"qa-template-a-{suffix}");
            templateB = await InsertTemplateAsync(connection, $"qa-template-b-{suffix}");
            await InsertSectionDefinitionAsync(connection, code, "Default_Section", "Custom", isActive: true);
            await InsertSkpdTemplateAsync(connection, fixture.TenantAId, templateA);
            await InsertSkpdTemplateAsync(connection, fixture.TenantBId, templateB);
            await InsertTemplateSectionAsync(connection, templateA, code, 1);
            await InsertTemplateSectionAsync(connection, templateB, code, 1);

            var valid = await service.GetPublicByTenantTemplateAsync(fixture.TenantAId, templateA);
            var omittedTemplateId = await service.GetPublicByTenantTemplateAsync(fixture.TenantAId, null);
            var crossTenant = await service.GetPublicByTenantTemplateAsync(fixture.TenantAId, templateB);
            var arbitrary = await service.GetPublicByTenantTemplateAsync(fixture.TenantAId, templateB + 1000);

            Assert.NotNull(valid);
            Assert.Single(valid);
            Assert.Single(omittedTemplateId!);
            Assert.Null(crossTenant);
            Assert.Null(arbitrary);
        }
        finally
        {
            await CleanupTemplateContractAsync(connection, [templateA, templateB], [code]);
        }
    }

    [Fact]
    public async Task PublicMenu_FiltersInactiveDraftDeletedCrossTenantOrphanAndUnsafeItems()
    {
        var service = new MenuService(fixture.Factory);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        int menuId = 0;
        var pageIds = new List<long>();

        await using var connection = await fixture.Factory.CreateOpenConnectionAsync();
        try
        {
            var publishedPage = await InsertPageAsync(connection, fixture.TenantAId, fixture.UserId, $"qa-menu-published-{suffix}", "published");
            var draftPage = await InsertPageAsync(connection, fixture.TenantAId, fixture.UserId, $"qa-menu-draft-{suffix}", "draft");
            var deletedPage = await InsertPageAsync(connection, fixture.TenantAId, fixture.UserId, $"qa-menu-deleted-{suffix}", "published", deleted: true);
            var crossTenantPage = await InsertPageAsync(connection, fixture.TenantBId, fixture.UserId, $"qa-menu-cross-{suffix}", "published");
            pageIds.AddRange([publishedPage, draftPage, deletedPage, crossTenantPage]);

            menuId = await InsertMenuAsync(connection, fixture.TenantAId, $"QA Menu {suffix}");
            var inactiveParent = await InsertMenuItemAsync(connection, menuId, null, null, "Inactive parent", "#", 1, isActive: false);

            await InsertMenuItemAsync(connection, menuId, null, publishedPage, "Published page", "", 2);
            await InsertMenuItemAsync(connection, menuId, null, draftPage, "Draft page", "", 3);
            await InsertMenuItemAsync(connection, menuId, null, deletedPage, "Deleted page", "", 4);
            await InsertMenuItemAsync(connection, menuId, null, crossTenantPage, "Cross tenant page", "", 5);
            await InsertMenuItemAsync(connection, menuId, null, null, "Inactive item", "/inactive", 6, isActive: false);
            await InsertMenuItemAsync(connection, menuId, inactiveParent, null, "Orphan child", "/orphan", 7);
            await InsertMenuItemAsync(connection, menuId, null, null, "External", "https://example.go.id/path", 8);
            await InsertMenuItemAsync(connection, menuId, null, null, "Unsafe", "javascript:alert(1)", 9);
            await InsertMenuItemAsync(connection, menuId, null, null, "Internal", "/tenant-site/example", 10);

            var menu = await service.GetPublicBySkpdIdAsync(fixture.TenantAId);
            var titles = Flatten(menu!.Items).Select(item => item.Title).ToHashSet();
            var urls = Flatten(menu.Items).Select(item => item.Url).ToList();

            Assert.Contains("Published page", titles);
            Assert.Contains("External", titles);
            Assert.DoesNotContain("Inactive item", titles);
            Assert.DoesNotContain("Draft page", titles);
            Assert.DoesNotContain("Deleted page", titles);
            Assert.DoesNotContain("Cross tenant page", titles);
            Assert.DoesNotContain("Orphan child", titles);
            Assert.DoesNotContain("Unsafe", titles);
            Assert.DoesNotContain("Internal", titles);
            Assert.Contains($"/halaman/qa-menu-published-{suffix}", urls);
            Assert.Contains("https://example.go.id/path", urls);
        }
        finally
        {
            await CleanupMenuAsync(connection, menuId, pageIds);
        }
    }

    [Fact]
    public async Task PublicHero_FiltersInactiveSlidesSortsAndRejectsUnsafeButtonUrls()
    {
        var service = new SkpdHeroSettingsService(fixture.Factory, fixture.MediaUrlPolicy);
        int heroId = 0;

        await using var connection = await fixture.Factory.CreateOpenConnectionAsync();
        try
        {
            await DeleteHeroAsync(connection, fixture.TenantAId);
            heroId = await InsertHeroAsync(connection, fixture.TenantAId, isActive: true);
            await InsertHeroSlideAsync(connection, heroId, "/uploads/qa/second.jpg", "Second", "/berita", 2, isActive: true);
            await InsertHeroSlideAsync(connection, heroId, "/uploads/qa/first.jpg", "First", "javascript:alert(1)", 1, isActive: true);
            await InsertHeroSlideAsync(connection, heroId, "/uploads/qa/inactive.jpg", "Inactive", "/inactive", 0, isActive: false);

            var publicHero = await service.GetPublicBySkpdIdAsync(fixture.TenantAId);

            Assert.NotNull(publicHero);
            Assert.Equal(["First", "Second"], publicHero.Slides.Select(slide => slide.Title ?? string.Empty).ToArray());
            Assert.Null(publicHero.Slides[0].ButtonUrl);
            Assert.Equal("/berita", publicHero.Slides[1].ButtonUrl);

            await DeleteHeroAsync(connection, fixture.TenantAId);
            _ = await InsertHeroAsync(connection, fixture.TenantAId, isActive: false);
            Assert.Null(await service.GetPublicBySkpdIdAsync(fixture.TenantAId));
        }
        finally
        {
            await DeleteHeroAsync(connection, fixture.TenantAId);
        }
    }

    [Fact]
    public async Task RenderConfig_ExcludesInvalidSectionsAndDoesNotUseGlobalContact()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var activeCode = $"qa_active_{suffix}";
        var disabledCode = $"qa_disabled_{suffix}";
        var inactiveCode = $"qa_inactive_{suffix}";
        var invalidRendererCode = $"qa_bad_renderer_{suffix}";
        var invalidDataCode = $"qa_bad_data_{suffix}";
        var tenantOnlyCode = $"qa_tenant_only_{suffix}";
        var missingCode = $"qa_missing_{suffix}";
        int templateId = 0;

        await using var connection = await fixture.Factory.CreateOpenConnectionAsync();
        try
        {
            templateId = await InsertTemplateAsync(connection, $"qa-render-{suffix}");
            await InsertSkpdTemplateAsync(connection, fixture.TenantAId, templateId);
            await InsertSectionDefinitionAsync(connection, activeCode, "news_grid", "berita", isActive: true);
            await InsertSectionDefinitionAsync(connection, disabledCode, "default_section", "custom", isActive: true);
            await InsertSectionDefinitionAsync(connection, inactiveCode, "default_section", "custom", isActive: false);
            await InsertSectionDefinitionAsync(connection, invalidRendererCode, "raw_component", "custom", isActive: true);
            await InsertSectionDefinitionAsync(connection, invalidDataCode, "default_section", "raw_sql", isActive: true);
            await InsertSectionDefinitionAsync(connection, tenantOnlyCode, "default_section", "custom", isActive: true);

            await InsertTemplateSectionAsync(connection, templateId, activeCode, 2);
            await InsertTemplateSectionAsync(connection, templateId, disabledCode, 1);
            await InsertTemplateSectionAsync(connection, templateId, inactiveCode, 3);
            await InsertTemplateSectionAsync(connection, templateId, invalidRendererCode, 4);
            await InsertTemplateSectionAsync(connection, templateId, invalidDataCode, 5);

            await InsertSkpdSectionAsync(connection, fixture.TenantAId, disabledCode, isEnabled: false, 1);
            await InsertSkpdSectionAsync(connection, fixture.TenantAId, tenantOnlyCode, isEnabled: true, 6);
            await InsertSkpdSectionAsync(connection, fixture.TenantAId, missingCode, isEnabled: true, 7);
            await InsertSkpdSectionAsync(connection, fixture.TenantAId, "Kontak", isEnabled: true, 8);

            var config = await CreateRenderConfigService().GetByHostAsync(fixture.TenantADomain);
            var codes = config!.Sections.Select(section => section.SectionCode).ToHashSet(StringComparer.OrdinalIgnoreCase);

            Assert.Contains(activeCode, codes);
            Assert.Contains(tenantOnlyCode, codes);
            Assert.Contains("Kontak", codes);
            Assert.DoesNotContain(disabledCode, codes);
            Assert.DoesNotContain(inactiveCode, codes);
            Assert.DoesNotContain(invalidRendererCode, codes);
            Assert.DoesNotContain(invalidDataCode, codes);
            Assert.DoesNotContain(missingCode, codes);
            Assert.DoesNotContain(config.Sections, section => section.RendererKey == "raw_component" || section.DataSourceKey == "raw_sql");

            var contact = Assert.IsType<PublicContactDto>(
                config.Sections.Single(section => section.SectionCode.Equals("Kontak", StringComparison.OrdinalIgnoreCase)).Data);
            Assert.Null(contact.Email);
            Assert.Null(contact.NoTelepon);
            Assert.Null(contact.Alamat);
        }
        finally
        {
            await CleanupTemplateContractAsync(
                connection,
                [templateId],
                [activeCode, disabledCode, inactiveCode, invalidRendererCode, invalidDataCode, tenantOnlyCode, missingCode]);
            await DeleteSkpdSectionAsync(connection, fixture.TenantAId, "Kontak");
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

    private static IEnumerable<MenuItemNode> Flatten(IEnumerable<MenuItemNode> items)
    {
        foreach (var item in items)
        {
            yield return item;
            foreach (var child in Flatten(item.Children))
                yield return child;
        }
    }

    private static async Task<int> InsertTemplateAsync(MySqlConnection connection, string code)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO templates (name, code, is_active)
            VALUES (@name, @code, 1);
            SELECT LAST_INSERT_ID();";
        cmd.Parameters.AddWithValue("@name", code);
        cmd.Parameters.AddWithValue("@code", code);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync());
    }

    private static async Task InsertSkpdTemplateAsync(MySqlConnection connection, int skpdId, int templateId)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO skpd_templates (skpd_id, template_id, custom_css)
            VALUES (@skpdId, @templateId, '.qa { color: red; }')
            ON DUPLICATE KEY UPDATE template_id = VALUES(template_id), custom_css = VALUES(custom_css)";
        cmd.Parameters.AddWithValue("@skpdId", skpdId);
        cmd.Parameters.AddWithValue("@templateId", templateId);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task InsertSectionDefinitionAsync(
        MySqlConnection connection,
        string code,
        string rendererKey,
        string dataSourceKey,
        bool isActive)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO section_definitions
                (section_code, display_name, renderer_key, data_source_key, is_active)
            VALUES (@code, @displayName, @rendererKey, @dataSourceKey, @isActive)
            ON DUPLICATE KEY UPDATE
                display_name = VALUES(display_name),
                renderer_key = VALUES(renderer_key),
                data_source_key = VALUES(data_source_key),
                is_active = VALUES(is_active)";
        cmd.Parameters.AddWithValue("@code", code);
        cmd.Parameters.AddWithValue("@displayName", code);
        cmd.Parameters.AddWithValue("@rendererKey", rendererKey);
        cmd.Parameters.AddWithValue("@dataSourceKey", dataSourceKey);
        cmd.Parameters.AddWithValue("@isActive", isActive ? 1 : 0);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task InsertTemplateSectionAsync(MySqlConnection connection, int templateId, string code, int order)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO template_sections (template_id, section_code, default_order)
            VALUES (@templateId, @code, @order)";
        cmd.Parameters.AddWithValue("@templateId", templateId);
        cmd.Parameters.AddWithValue("@code", code);
        cmd.Parameters.AddWithValue("@order", order);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task InsertSkpdSectionAsync(
        MySqlConnection connection,
        int skpdId,
        string code,
        bool isEnabled,
        int order)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO skpd_sections
                (skpd_id, section_code, section_type, is_enabled, sort_order, content_data)
            VALUES (@skpdId, @code, 'default', @isEnabled, @order, JSON_OBJECT('html', 'QA'))";
        cmd.Parameters.AddWithValue("@skpdId", skpdId);
        cmd.Parameters.AddWithValue("@code", code);
        cmd.Parameters.AddWithValue("@isEnabled", isEnabled ? 1 : 0);
        cmd.Parameters.AddWithValue("@order", order);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<long> InsertPageAsync(
        MySqlConnection connection,
        int skpdId,
        long userId,
        string slug,
        string status,
        bool deleted = false)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO pages (skpd_id, title, slug, content, status, created_by, deleted_at)
            VALUES (@skpdId, @title, @slug, '<p>QA</p>', @status, @userId,
                    CASE WHEN @deleted = 1 THEN UTC_TIMESTAMP() ELSE NULL END);
            SELECT LAST_INSERT_ID();";
        cmd.Parameters.AddWithValue("@skpdId", skpdId);
        cmd.Parameters.AddWithValue("@title", slug);
        cmd.Parameters.AddWithValue("@slug", slug);
        cmd.Parameters.AddWithValue("@status", status);
        cmd.Parameters.AddWithValue("@userId", userId);
        cmd.Parameters.AddWithValue("@deleted", deleted ? 1 : 0);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    private static async Task<int> InsertMenuAsync(MySqlConnection connection, int skpdId, string name)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO menus (skpd_id, name)
            VALUES (@skpdId, @name);
            SELECT LAST_INSERT_ID();";
        cmd.Parameters.AddWithValue("@skpdId", skpdId);
        cmd.Parameters.AddWithValue("@name", name);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync());
    }

    private static async Task<int> InsertMenuItemAsync(
        MySqlConnection connection,
        int menuId,
        int? parentId,
        long? pageId,
        string title,
        string url,
        int sortOrder,
        bool isActive = true)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO menu_items (menu_id, parent_id, page_id, title, url, sort_order, is_active)
            VALUES (@menuId, @parentId, @pageId, @title, @url, @sortOrder, @isActive);
            SELECT LAST_INSERT_ID();";
        cmd.Parameters.AddWithValue("@menuId", menuId);
        cmd.Parameters.AddWithValue("@parentId", parentId.HasValue ? parentId.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("@pageId", pageId.HasValue ? pageId.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("@title", title);
        cmd.Parameters.AddWithValue("@url", url);
        cmd.Parameters.AddWithValue("@sortOrder", sortOrder);
        cmd.Parameters.AddWithValue("@isActive", isActive ? 1 : 0);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync());
    }

    private static async Task<int> InsertHeroAsync(MySqlConnection connection, int skpdId, bool isActive)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO skpd_hero_settings (skpd_id, hero_type, title, is_active)
            VALUES (@skpdId, 'slider', 'QA Hero', @isActive);
            SELECT LAST_INSERT_ID();";
        cmd.Parameters.AddWithValue("@skpdId", skpdId);
        cmd.Parameters.AddWithValue("@isActive", isActive ? 1 : 0);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync());
    }

    private static async Task InsertHeroSlideAsync(
        MySqlConnection connection,
        int heroId,
        string imageUrl,
        string title,
        string buttonUrl,
        int sortOrder,
        bool isActive)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO skpd_hero_slides
                (hero_setting_id, image_url, title, button_url, text_align, sort_order, is_active)
            VALUES (@heroId, @imageUrl, @title, @buttonUrl, 'middle-center', @sortOrder, @isActive)";
        cmd.Parameters.AddWithValue("@heroId", heroId);
        cmd.Parameters.AddWithValue("@imageUrl", imageUrl);
        cmd.Parameters.AddWithValue("@title", title);
        cmd.Parameters.AddWithValue("@buttonUrl", buttonUrl);
        cmd.Parameters.AddWithValue("@sortOrder", sortOrder);
        cmd.Parameters.AddWithValue("@isActive", isActive ? 1 : 0);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task CleanupTemplateContractAsync(
        MySqlConnection connection,
        IReadOnlyCollection<int> templateIds,
        IReadOnlyCollection<string> sectionCodes)
    {
        if (templateIds.Count > 0)
        {
            var templateParams = templateIds.Select((_, index) => $"@templateId{index}").ToArray();
            await ExecuteAsync(connection, $"DELETE FROM skpd_templates WHERE template_id IN ({string.Join(",", templateParams)})",
                templateIds.Select((id, index) => ($"@templateId{index}", (object)id)));
            await ExecuteAsync(connection, $"DELETE FROM template_sections WHERE template_id IN ({string.Join(",", templateParams)})",
                templateIds.Select((id, index) => ($"@templateId{index}", (object)id)));
            await ExecuteAsync(connection, $"DELETE FROM templates WHERE id IN ({string.Join(",", templateParams)})",
                templateIds.Select((id, index) => ($"@templateId{index}", (object)id)));
        }

        foreach (var code in sectionCodes)
            await DeleteSkpdSectionAsync(connection, null, code);

        if (sectionCodes.Count > 0)
        {
            var codeParams = sectionCodes.Select((_, index) => $"@code{index}").ToArray();
            await ExecuteAsync(connection, $"DELETE FROM section_definitions WHERE section_code IN ({string.Join(",", codeParams)})",
                sectionCodes.Select((code, index) => ($"@code{index}", (object)code)));
        }
    }

    private static async Task CleanupMenuAsync(MySqlConnection connection, int menuId, IReadOnlyCollection<long> pageIds)
    {
        if (menuId > 0)
            await ExecuteAsync(connection, "DELETE FROM menus WHERE id = @id", [("@id", menuId)]);

        if (pageIds.Count > 0)
        {
            var pageParams = pageIds.Select((_, index) => $"@pageId{index}").ToArray();
            await ExecuteAsync(connection, $"DELETE FROM pages WHERE id IN ({string.Join(",", pageParams)})",
                pageIds.Select((id, index) => ($"@pageId{index}", (object)id)));
        }
    }

    private static async Task DeleteHeroAsync(MySqlConnection connection, int skpdId) =>
        await ExecuteAsync(connection, "DELETE FROM skpd_hero_settings WHERE skpd_id = @skpdId", [("@skpdId", skpdId)]);

    private static async Task DeleteSkpdSectionAsync(MySqlConnection connection, int? skpdId, string sectionCode)
    {
        if (skpdId.HasValue)
        {
            await ExecuteAsync(connection,
                "DELETE FROM skpd_sections WHERE skpd_id = @skpdId AND section_code = @code",
                [("@skpdId", skpdId.Value), ("@code", sectionCode)]);
            return;
        }

        await ExecuteAsync(connection, "DELETE FROM skpd_sections WHERE section_code = @code", [("@code", sectionCode)]);
    }

    private static async Task ExecuteAsync(
        MySqlConnection connection,
        string sql,
        IEnumerable<(string Name, object Value)> parameters)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters)
            cmd.Parameters.AddWithValue(name, value);
        await cmd.ExecuteNonQueryAsync();
    }

    private sealed class TestHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "Phase4BPublicContractTests";
        public string ContentRootPath { get; set; } = Directory.GetCurrentDirectory();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
