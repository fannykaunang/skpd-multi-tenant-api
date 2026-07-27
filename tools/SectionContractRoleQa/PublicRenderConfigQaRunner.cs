using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MySqlConnector;

public sealed record PublicRenderConfigQaOptions(
    string ApiBaseUrl,
    string FrontendBaseUrl,
    string PublicHost,
    string ReportPath,
    string JsonReportPath,
    string ScreenshotDir,
    string FrontendRoot,
    string OtpHashKey,
    string? ChromePath,
    int ChromeDebugPort,
    bool KeepBrowser);

public sealed record PublicRenderConfigQaReport(
    DateTimeOffset GeneratedAt,
    string ApiBaseUrl,
    string FrontendBaseUrl,
    string PublicHost,
    string Driver,
    PublicRenderSeedInfo Seed,
    IReadOnlyList<PublicRenderCheck> Checks,
    IReadOnlyList<PublicRenderSectionSnapshot> Sections,
    PublicRenderBrowserResult Browser)
{
    public bool Pass => Checks.All(check => check.Pass) && Browser.Pass;
}

public sealed record PublicRenderSeedInfo(
    int SkpdId,
    int TemplateId,
    int HeroSettingId,
    int HeroSlideId,
    string Slug,
    string Domain,
    string TenantName);

public sealed record PublicRenderCheck(
    string Label,
    string Expected,
    string Actual,
    bool Pass);

public sealed record PublicRenderSectionSnapshot(
    string SectionCode,
    string Title,
    string RendererKey,
    string DataSourceKey,
    string SectionType,
    int SortOrder,
    int? Limit,
    bool HasConfig,
    bool HasData);

public sealed record PublicRenderBrowserResult(
    string Url,
    string FinalPath,
    string FinalHostname,
    string NewsNavigationPath,
    string CanonicalUrl,
    string OpenGraphUrl,
    bool InternalPrefixLeaked,
    string ScreenshotPath,
    bool InitialSlideHeadingVisible,
    bool FinalSlideHeadingVisible,
    IReadOnlyList<string> ExpectedTexts,
    IReadOnlyList<string> MissingTexts)
{
    public bool Pass => MissingTexts.Count == 0
        && InitialSlideHeadingVisible
        && FinalSlideHeadingVisible
        && FinalPath == "/"
        && Uri.TryCreate(Url, UriKind.Absolute, out var publicUri)
        && FinalHostname == publicUri.Host
        && NewsNavigationPath == "/berita"
        && !InternalPrefixLeaked
        && SamePublicUrl(CanonicalUrl, Url)
        && SamePublicUrl(OpenGraphUrl, Url);

    private static bool SamePublicUrl(string left, string right)
    {
        return Uri.TryCreate(left, UriKind.Absolute, out var leftUri)
            && Uri.TryCreate(right, UriKind.Absolute, out var rightUri)
            && leftUri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            && leftUri.IsDefaultPort
            && IsHttpScheme(rightUri)
            && string.Equals(leftUri.Host, rightUri.Host, StringComparison.OrdinalIgnoreCase)
            && string.Equals(leftUri.AbsolutePath.TrimEnd('/'), rightUri.AbsolutePath.TrimEnd('/'), StringComparison.Ordinal)
            && string.Equals(leftUri.Query, rightUri.Query, StringComparison.Ordinal);
    }

    private static bool IsHttpScheme(Uri uri) =>
        uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
        || uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
}

public sealed record PublicRenderQaAccount(
    string Username,
    string Email,
    string Password);

public sealed record PublicRenderCsrfResult(
    int CsrfStatus = 0,
    string? CsrfToken = null,
    string? FailureReason = null);

public sealed record PublicRenderVerifyResult(
    int VerifyOtpStatus = 0,
    int AuthMeStatus = 0,
    string? FinalPath = null,
    string? FailureReason = null);

public sealed record PublicRenderSaveButtonResult(
    string Status,
    string Path,
    string Heading,
    IReadOnlyList<string> Buttons);

public sealed record PublicRenderSlideMutationResult(
    int StatusCode,
    string Body)
{
    public bool IsSuccessStatusCode => StatusCode is >= 200 and <= 299;
}

public sealed record PublicRenderHeadingResult(
    bool Visible,
    string Status,
    string Text);

internal static class PublicRenderConfigQaRunner
{
    public const string DefaultSlug = "qa-render-contract";

    private const string TenantCode = "QA_RENDER";
    private const string TenantName = "QA Render Contract SKPD";
    private const string TenantDomain = "qa-render-contract.merauke.go.id";
    private const string UnknownTenantDomain = "qa-unknown.merauke.go.id";
    private const string InactiveTenantDomain = "qa-inactive.merauke.go.id";
    private const string DeletedTenantDomain = "qa-deleted.merauke.go.id";
    private const string TemplateCode = "qa-render-contract-template";
    private const string TemplateName = "QA Render Contract Template";
    private const string TemplateFallbackSection = "QA_RENDER_TEMPLATE_FALLBACK";
    private const string HeroSection = "QA_RENDER_HERO";
    private const string AboutSection = "QA_RENDER_ABOUT";
    private const string NewsSection = "QA_RENDER_NEWS";
    private const string HeroMarker = "QA Render Hero Marker";
    private const string CacheInvalidatedHeroMarker = "QA Render Hero Cache Invalidated";
    private const string HeroSlideMarker = "QA Render Hero Slide Marker";
    private const string CacheInvalidatedHeroSlideMarker = "QA Render Hero Slide Cache Invalidated";
    private const string HeroSlideSubtitle = "QA render-config slider smoke";
    private const string AboutMarker = "QA_RENDER_CONFIG_MARKER";
    private const int ViewportWidth = 1440;
    private const int ViewportHeight = 1000;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    private static string GetHeroSlideImageUrl(int skpdId) =>
        $"/uploads/{skpdId}/2026/07/qa-render-hero-slide.jpg";

    public static async Task<PublicRenderConfigQaReport> RunAsync(
        MySqlConnection connection,
        PublicRenderConfigQaOptions options,
        CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(options.ReportPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(options.JsonReportPath)!);
        Directory.CreateDirectory(options.ScreenshotDir);

        var seed = await SeedAsync(connection, options.PublicHost, cancellationToken);
        var registry = LoadFrontendRegistry(options.FrontendRoot);

        var checks = new List<PublicRenderCheck>();
        IReadOnlyList<PublicRenderSectionSnapshot> sections = [];
        PublicRenderBrowserResult? browser = null;
        var cleanupCheckAdded = false;

        try
        {
            await ValidateFrontendTenantRoutingAsync(options, checks, cancellationToken);
            await MutateHeroThroughApiAsync(
                connection,
                seed,
                options.ApiBaseUrl,
                options.FrontendBaseUrl,
                options.OtpHashKey,
                CacheInvalidatedHeroMarker,
                "QA render-config parent cache invalidation",
                cancellationToken);

            var warmedRenderConfig = await FetchRenderConfigAsync(options.ApiBaseUrl, options.PublicHost, cancellationToken);
            var warmedHero = GetHeroSection(warmedRenderConfig);
            AddCheck(
                checks,
                "Active slide title before browser mutation",
                HeroSlideMarker,
                GetActiveSlideTitle(warmedHero));

            sections = ExtractSections(warmedRenderConfig);
            ValidateRenderConfig(warmedRenderConfig, sections, registry, options.PublicHost, seed, CacheInvalidatedHeroMarker, checks);

            browser = await RunBrowserSmokeAsync(connection, options, seed, checks, cancellationToken);

            await RestoreQaHeroFixtureAsync(connection, options, seed, cancellationToken);
            cleanupCheckAdded = true;
            AddCheck(checks, "Fixture cleanup", "restored", await GetFixtureCleanupStatusAsync(connection, seed, cancellationToken));

            var report = new PublicRenderConfigQaReport(
                DateTimeOffset.Now,
                options.ApiBaseUrl,
                options.FrontendBaseUrl,
                options.PublicHost,
                "Chrome CDP headless",
                seed,
                checks,
                sections,
                browser);

            await File.WriteAllTextAsync(options.JsonReportPath, JsonSerializer.Serialize(report, JsonOptions), Encoding.UTF8, cancellationToken);
            await File.WriteAllTextAsync(options.ReportPath, BuildMarkdown(report), Encoding.UTF8, cancellationToken);

            return report;
        }
        finally
        {
            if (!cleanupCheckAdded)
                await RestoreQaHeroFixtureAsync(connection, options, seed, CancellationToken.None);
        }
    }

    private static async Task<PublicRenderSeedInfo> SeedAsync(
        MySqlConnection connection,
        string publicHost,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(publicHost, TenantDomain, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Public render smoke FASE 3 harus memakai host QA resmi {TenantDomain}.");

        var slug = NormalizeHostToSlug(publicHost);
        var skpdId = await EnsureSkpdAsync(connection, slug, cancellationToken);
        var templateId = await EnsureTemplateAsync(connection, cancellationToken);
        await EnsureSkpdTemplateAsync(connection, skpdId, templateId, cancellationToken);
        await EnsureSectionDefinitionAsync(
            connection,
            TemplateFallbackSection,
            "QA Template Fallback",
            "default_section",
            "custom",
            null,
            CreateHtmlConfigSchema(),
            cancellationToken);
        await EnsureSectionDefinitionAsync(
            connection,
            HeroSection,
            "QA Render Hero",
            "hero_slider",
            "hero",
            null,
            null,
            cancellationToken);
        await EnsureSectionDefinitionAsync(
            connection,
            AboutSection,
            "QA Render Contract Section",
            "about_block",
            "custom",
            null,
            CreateHtmlConfigSchema(),
            cancellationToken);
        await EnsureSectionDefinitionAsync(
            connection,
            NewsSection,
            "QA Render News",
            "news_grid",
            "berita",
            3,
            CreateLimitConfigSchema(),
            cancellationToken);

        await ResetTemplateSectionsAsync(connection, templateId, cancellationToken);
        await InsertTemplateSectionAsync(connection, templateId, TemplateFallbackSection, 5, cancellationToken);

        await ResetSkpdSectionsAsync(connection, skpdId, cancellationToken);
        await InsertSkpdSectionAsync(connection, skpdId, HeroSection, "default", 10, "QA Render Hero", null, cancellationToken);
        await InsertSkpdSectionAsync(
            connection,
            skpdId,
            AboutSection,
            "html_block",
            20,
            "QA Render Contract Section",
            new
            {
                html = $"<p>{AboutMarker}</p>",
                qaMarker = AboutMarker,
            },
            cancellationToken);
        await InsertSkpdSectionAsync(
            connection,
            skpdId,
            NewsSection,
            "default",
            30,
            "QA Render News",
            new { limit = 3 },
            cancellationToken);

        var heroSettingId = await EnsureHeroSettingsAsync(connection, skpdId, cancellationToken);
        var heroSlideId = await EnsureHeroSlideFixtureAsync(connection, heroSettingId, skpdId, cancellationToken);
        await EnsureUnavailableTenantAsync(connection, "QA_RENDER_INACTIVE", "qa-inactive", InactiveTenantDomain, false, false, cancellationToken);
        await EnsureUnavailableTenantAsync(connection, "QA_RENDER_DELETED", "qa-deleted", DeletedTenantDomain, true, true, cancellationToken);

        return new PublicRenderSeedInfo(skpdId, templateId, heroSettingId, heroSlideId, slug, TenantDomain, TenantName);
    }

    private static async Task EnsureUnavailableTenantAsync(
        MySqlConnection connection,
        string code,
        string slug,
        string domain,
        bool isActive,
        bool isDeleted,
        CancellationToken cancellationToken)
    {
        var id = await ExecuteScalarAsync<int?>(
            connection,
            "SELECT id FROM skpd WHERE kode = @code OR domain = @domain LIMIT 1",
            new Dictionary<string, object?> { ["@code"] = code, ["@domain"] = domain },
            cancellationToken);

        if (id.HasValue)
        {
            await ExecuteNonQueryAsync(
                connection,
                """
                UPDATE skpd
                SET kode = @code,
                    nama = @name,
                    slug = @slug,
                    domain = @domain,
                    is_active = @isActive,
                    deleted_at = CASE WHEN @isDeleted = 1 THEN UTC_TIMESTAMP() ELSE NULL END,
                    updated_at = UTC_TIMESTAMP()
                WHERE id = @id
                """,
                new Dictionary<string, object?>
                {
                    ["@id"] = id.Value,
                    ["@code"] = code,
                    ["@name"] = $"{code} SKPD",
                    ["@slug"] = slug,
                    ["@domain"] = domain,
                    ["@isActive"] = isActive,
                    ["@isDeleted"] = isDeleted,
                },
                cancellationToken);
            return;
        }

        await ExecuteNonQueryAsync(
            connection,
            """
            INSERT INTO skpd
                (kode, nama, slug, domain, primary_color, secondary_color, theme_type, layout_type, is_active, created_at, updated_at, deleted_at)
            VALUES
                (@code, @name, @slug, @domain, '#005BAC', '#F9B233', 'qa', 'default', @isActive, UTC_TIMESTAMP(), UTC_TIMESTAMP(),
                 CASE WHEN @isDeleted = 1 THEN UTC_TIMESTAMP() ELSE NULL END)
            """,
            new Dictionary<string, object?>
            {
                ["@code"] = code,
                ["@name"] = $"{code} SKPD",
                ["@slug"] = slug,
                ["@domain"] = domain,
                ["@isActive"] = isActive,
                ["@isDeleted"] = isDeleted,
            },
            cancellationToken);
    }

    private static async Task<int> EnsureSkpdAsync(
        MySqlConnection connection,
        string slug,
        CancellationToken cancellationToken)
    {
        var id = await ExecuteScalarAsync<int?>(
            connection,
            """
            SELECT id
            FROM skpd
            WHERE slug = @slug OR kode = @kode OR domain = @domain
            ORDER BY id ASC
            LIMIT 1
            """,
            new Dictionary<string, object?>
            {
                ["@slug"] = slug,
                ["@kode"] = TenantCode,
                ["@domain"] = TenantDomain,
            },
            cancellationToken);

        if (id.HasValue)
        {
            await ExecuteNonQueryAsync(
                connection,
                """
                UPDATE skpd
                SET kode = @kode,
                    nama = @nama,
                    slug = @slug,
                    domain = @domain,
                    logo_url = NULL,
                    primary_color = @primaryColor,
                    secondary_color = @secondaryColor,
                    theme_type = 'qa',
                    layout_type = 'default',
                    is_active = 1,
                    deleted_at = NULL,
                    updated_at = UTC_TIMESTAMP()
                WHERE id = @id
                """,
                new Dictionary<string, object?>
                {
                    ["@id"] = id.Value,
                    ["@kode"] = TenantCode,
                    ["@nama"] = TenantName,
                    ["@slug"] = slug,
                    ["@domain"] = TenantDomain,
                    ["@primaryColor"] = "#005BAC",
                    ["@secondaryColor"] = "#F9B233",
                },
                cancellationToken);
            return id.Value;
        }

        return await ExecuteScalarAsync<int>(
            connection,
            """
            INSERT INTO skpd
                (kode, nama, slug, domain, logo_url, primary_color, secondary_color, theme_type, layout_type, is_active, created_at, updated_at, deleted_at)
            VALUES
                (@kode, @nama, @slug, @domain, NULL, @primaryColor, @secondaryColor, 'qa', 'default', 1, UTC_TIMESTAMP(), UTC_TIMESTAMP(), NULL);
            SELECT LAST_INSERT_ID();
            """,
            new Dictionary<string, object?>
            {
                ["@kode"] = TenantCode,
                ["@nama"] = TenantName,
                ["@slug"] = slug,
                ["@domain"] = TenantDomain,
                ["@primaryColor"] = "#005BAC",
                ["@secondaryColor"] = "#F9B233",
            },
            cancellationToken);
    }

    private static async Task<int> EnsureTemplateAsync(MySqlConnection connection, CancellationToken cancellationToken)
    {
        var id = await ExecuteScalarAsync<int?>(
            connection,
            "SELECT id FROM templates WHERE code = @code LIMIT 1",
            new Dictionary<string, object?> { ["@code"] = TemplateCode },
            cancellationToken);

        if (id.HasValue)
        {
            await ExecuteNonQueryAsync(
                connection,
                """
                UPDATE templates
                SET name = @name,
                    description = @description,
                    preview_image = NULL,
                    is_active = 1
                WHERE id = @id
                """,
                new Dictionary<string, object?>
                {
                    ["@id"] = id.Value,
                    ["@name"] = TemplateName,
                    ["@description"] = "QA template for public render-config smoke.",
                },
                cancellationToken);
            return id.Value;
        }

        return await ExecuteScalarAsync<int>(
            connection,
            """
            INSERT INTO templates (name, code, description, preview_image, is_active, created_at)
            VALUES (@name, @code, @description, NULL, 1, UTC_TIMESTAMP());
            SELECT LAST_INSERT_ID();
            """,
            new Dictionary<string, object?>
            {
                ["@name"] = TemplateName,
                ["@code"] = TemplateCode,
                ["@description"] = "QA template for public render-config smoke.",
            },
            cancellationToken);
    }

    private static async Task EnsureSkpdTemplateAsync(
        MySqlConnection connection,
        int skpdId,
        int templateId,
        CancellationToken cancellationToken)
    {
        var id = await ExecuteScalarAsync<int?>(
            connection,
            "SELECT id FROM skpd_templates WHERE skpd_id = @skpdId LIMIT 1",
            new Dictionary<string, object?> { ["@skpdId"] = skpdId },
            cancellationToken);

        var parameters = new Dictionary<string, object?>
        {
            ["@skpdId"] = skpdId,
            ["@templateId"] = templateId,
            ["@primaryColor"] = "#005BAC",
            ["@secondaryColor"] = "#F9B233",
            ["@fontFamily"] = "'Inter', sans-serif",
            ["@headerStyle"] = "compact",
            ["@footerStyle"] = "default",
            ["@heroLayout"] = "image",
            ["@customCss"] = null,
        };

        if (id.HasValue)
        {
            parameters["@id"] = id.Value;
            await ExecuteNonQueryAsync(
                connection,
                """
                UPDATE skpd_templates
                SET template_id = @templateId,
                    primary_color = @primaryColor,
                    secondary_color = @secondaryColor,
                    font_family = @fontFamily,
                    header_style = @headerStyle,
                    footer_style = @footerStyle,
                    hero_layout = @heroLayout,
                    custom_css = @customCss,
                    updated_at = UTC_TIMESTAMP()
                WHERE id = @id
                """,
                parameters,
                cancellationToken);
            return;
        }

        await ExecuteNonQueryAsync(
            connection,
            """
            INSERT INTO skpd_templates
                (skpd_id, template_id, primary_color, secondary_color, font_family, header_style, footer_style, hero_layout, custom_css, created_at, updated_at)
            VALUES
                (@skpdId, @templateId, @primaryColor, @secondaryColor, @fontFamily, @headerStyle, @footerStyle, @heroLayout, @customCss, UTC_TIMESTAMP(), UTC_TIMESTAMP())
            """,
            parameters,
            cancellationToken);
    }

    private static async Task EnsureSectionDefinitionAsync(
        MySqlConnection connection,
        string sectionCode,
        string displayName,
        string rendererKey,
        string dataSourceKey,
        int? defaultLimit,
        object? configSchema,
        CancellationToken cancellationToken)
    {
        var id = await ExecuteScalarAsync<int?>(
            connection,
            "SELECT id FROM section_definitions WHERE section_code = @sectionCode LIMIT 1",
            new Dictionary<string, object?> { ["@sectionCode"] = sectionCode },
            cancellationToken);

        var parameters = new Dictionary<string, object?>
        {
            ["@sectionCode"] = sectionCode,
            ["@displayName"] = displayName,
            ["@rendererKey"] = rendererKey,
            ["@dataSourceKey"] = dataSourceKey,
            ["@defaultLimit"] = defaultLimit,
            ["@configSchema"] = configSchema is null ? null : JsonSerializer.Serialize(configSchema),
        };

        if (id.HasValue)
        {
            parameters["@id"] = id.Value;
            await ExecuteNonQueryAsync(
                connection,
                """
                UPDATE section_definitions
                SET display_name = @displayName,
                    renderer_key = @rendererKey,
                    data_source_key = @dataSourceKey,
                    default_limit = @defaultLimit,
                    config_schema = @configSchema,
                    is_active = 1,
                    updated_at = UTC_TIMESTAMP()
                WHERE id = @id
                """,
                parameters,
                cancellationToken);
            return;
        }

        await ExecuteNonQueryAsync(
            connection,
            """
            INSERT INTO section_definitions
                (section_code, display_name, renderer_key, data_source_key, default_limit, config_schema, is_active, created_at, updated_at)
            VALUES
                (@sectionCode, @displayName, @rendererKey, @dataSourceKey, @defaultLimit, @configSchema, 1, UTC_TIMESTAMP(), UTC_TIMESTAMP())
            """,
            parameters,
            cancellationToken);
    }

    private static async Task ResetTemplateSectionsAsync(
        MySqlConnection connection,
        int templateId,
        CancellationToken cancellationToken)
    {
        await ExecuteNonQueryAsync(
            connection,
            "DELETE FROM template_sections WHERE template_id = @templateId",
            new Dictionary<string, object?> { ["@templateId"] = templateId },
            cancellationToken);
    }

    private static async Task InsertTemplateSectionAsync(
        MySqlConnection connection,
        int templateId,
        string sectionCode,
        int defaultOrder,
        CancellationToken cancellationToken)
    {
        await ExecuteNonQueryAsync(
            connection,
            """
            INSERT INTO template_sections (template_id, section_code, default_order)
            VALUES (@templateId, @sectionCode, @defaultOrder)
            """,
            new Dictionary<string, object?>
            {
                ["@templateId"] = templateId,
                ["@sectionCode"] = sectionCode,
                ["@defaultOrder"] = defaultOrder,
            },
            cancellationToken);
    }

    private static async Task ResetSkpdSectionsAsync(
        MySqlConnection connection,
        int skpdId,
        CancellationToken cancellationToken)
    {
        await ExecuteNonQueryAsync(
            connection,
            "DELETE FROM skpd_sections WHERE skpd_id = @skpdId",
            new Dictionary<string, object?> { ["@skpdId"] = skpdId },
            cancellationToken);
    }

    private static async Task InsertSkpdSectionAsync(
        MySqlConnection connection,
        int skpdId,
        string sectionCode,
        string sectionType,
        int sortOrder,
        string customTitle,
        object? contentData,
        CancellationToken cancellationToken)
    {
        await ExecuteNonQueryAsync(
            connection,
            """
            INSERT INTO skpd_sections
                (skpd_id, section_code, section_type, is_enabled, sort_order, custom_title, content_data)
            VALUES
                (@skpdId, @sectionCode, @sectionType, 1, @sortOrder, @customTitle, @contentData)
            """,
            new Dictionary<string, object?>
            {
                ["@skpdId"] = skpdId,
                ["@sectionCode"] = sectionCode,
                ["@sectionType"] = sectionType,
                ["@sortOrder"] = sortOrder,
                ["@customTitle"] = customTitle,
                ["@contentData"] = contentData is null ? null : JsonSerializer.Serialize(contentData),
            },
            cancellationToken);
    }

    private static async Task<int> EnsureHeroSettingsAsync(
        MySqlConnection connection,
        int skpdId,
        CancellationToken cancellationToken)
    {
        var id = await ExecuteScalarAsync<int?>(
            connection,
            "SELECT id FROM skpd_hero_settings WHERE skpd_id = @skpdId LIMIT 1",
            new Dictionary<string, object?> { ["@skpdId"] = skpdId },
            cancellationToken);

        var parameters = new Dictionary<string, object?>
        {
            ["@skpdId"] = skpdId,
            ["@heroType"] = "slider",
            ["@overlayOpacity"] = 0.2m,
            ["@height"] = "360px",
            ["@title"] = HeroMarker,
            ["@subtitle"] = "QA render-config public smoke",
            ["@backgroundImage"] = null,
            ["@videoUrl"] = null,
            ["@isActive"] = 1,
        };

        if (id.HasValue)
        {
            parameters["@id"] = id.Value;
            await ExecuteNonQueryAsync(
                connection,
                """
                UPDATE skpd_hero_settings
                SET hero_type = @heroType,
                    overlay_opacity = @overlayOpacity,
                    height = @height,
                    title = @title,
                    subtitle = @subtitle,
                    background_image = @backgroundImage,
                    video_url = @videoUrl,
                    is_active = @isActive,
                    updated_at = UTC_TIMESTAMP()
                WHERE id = @id
                """,
                parameters,
                cancellationToken);
            return id.Value;
        }

        return await ExecuteScalarAsync<int>(
            connection,
            """
            INSERT INTO skpd_hero_settings
                (skpd_id, hero_type, overlay_opacity, height, title, subtitle, background_image, video_url, is_active, created_at, updated_at)
            VALUES
                (@skpdId, @heroType, @overlayOpacity, @height, @title, @subtitle, @backgroundImage, @videoUrl, @isActive, UTC_TIMESTAMP(), UTC_TIMESTAMP());
            SELECT LAST_INSERT_ID();
            """,
            parameters,
            cancellationToken);
    }

    private static async Task<int> EnsureHeroSlideFixtureAsync(
        MySqlConnection connection,
        int heroSettingId,
        int skpdId,
        CancellationToken cancellationToken)
    {
        await ExecuteNonQueryAsync(
            connection,
            """
            UPDATE skpd_hero_slides
            SET is_active = 0,
                sort_order = CASE WHEN sort_order = 1 THEN 2 ELSE sort_order END,
                updated_at = UTC_TIMESTAMP()
            WHERE hero_setting_id = @heroSettingId
            """,
            new Dictionary<string, object?> { ["@heroSettingId"] = heroSettingId },
            cancellationToken);

        var id = await ExecuteScalarAsync<int?>(
            connection,
            """
            SELECT id
            FROM skpd_hero_slides
            WHERE hero_setting_id = @heroSettingId
              AND title IN (@initialTitle, @updatedTitle)
            ORDER BY id ASC
            LIMIT 1
            """,
            new Dictionary<string, object?>
            {
                ["@heroSettingId"] = heroSettingId,
                ["@initialTitle"] = HeroSlideMarker,
                ["@updatedTitle"] = CacheInvalidatedHeroSlideMarker,
            },
            cancellationToken);

        var parameters = new Dictionary<string, object?>
        {
            ["@heroSettingId"] = heroSettingId,
            ["@imageUrl"] = GetHeroSlideImageUrl(skpdId),
            ["@title"] = HeroSlideMarker,
            ["@subtitle"] = HeroSlideSubtitle,
            ["@buttonText"] = null,
            ["@buttonUrl"] = null,
            ["@buttonTarget"] = "_self",
            ["@textAlign"] = "middle-center",
            ["@sortOrder"] = 1,
            ["@isActive"] = 1,
        };

        if (id.HasValue)
        {
            parameters["@id"] = id.Value;
            await ExecuteNonQueryAsync(
                connection,
                """
                UPDATE skpd_hero_slides
                SET image_url = @imageUrl,
                    title = @title,
                    subtitle = @subtitle,
                    button_text = @buttonText,
                    button_url = @buttonUrl,
                    button_target = @buttonTarget,
                    text_align = @textAlign,
                    sort_order = @sortOrder,
                    is_active = @isActive,
                    updated_at = UTC_TIMESTAMP()
                WHERE id = @id
                """,
                parameters,
                cancellationToken);
            return id.Value;
        }

        return await ExecuteScalarAsync<int>(
            connection,
            """
            INSERT INTO skpd_hero_slides
                (hero_setting_id, image_url, title, subtitle, button_text, button_url, button_target, text_align, sort_order, is_active, created_at, updated_at)
            VALUES
                (@heroSettingId, @imageUrl, @title, @subtitle, @buttonText, @buttonUrl, @buttonTarget, @textAlign, @sortOrder, @isActive, UTC_TIMESTAMP(), UTC_TIMESTAMP());
            SELECT LAST_INSERT_ID();
            """,
            parameters,
            cancellationToken);
    }

    private static async Task<JsonElement> FetchRenderConfigAsync(
        string apiBaseUrl,
        string publicHost,
        CancellationToken cancellationToken)
    {
        using var client = new HttpClient();
        var url = $"{apiBaseUrl.TrimEnd('/')}/public/render-config?host={Uri.EscapeDataString(publicHost)}";
        using var response = await client.GetAsync(url, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"GET /public/render-config gagal: {(int)response.StatusCode} {response.StatusCode}. {body}");
        }

        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.Clone();
    }

    private static async Task MutateHeroThroughApiAsync(
        MySqlConnection connection,
        PublicRenderSeedInfo seed,
        string apiBaseUrl,
        string frontendBaseUrl,
        string otpHashKey,
        string title,
        string subtitle,
        CancellationToken cancellationToken)
    {
        var account = await SeedHeroQaAccountAsync(connection, seed.SkpdId, cancellationToken);
        var handler = new HttpClientHandler
        {
            CookieContainer = new CookieContainer(),
            UseCookies = true,
        };
        using var client = new HttpClient(handler)
        {
            BaseAddress = new Uri(EnsureTrailingSlash(apiBaseUrl)),
        };

        var otp = await SeedOtpAsync(connection, account.Email, otpHashKey, cancellationToken);
        using (var verifyResponse = await client.PostAsync(
                   "auth/verify-otp",
                   JsonBody(new { usernameOrEmail = account.Email, code = otp }),
                   cancellationToken))
        {
            await EnsureSuccessAsync(verifyResponse, "auth/verify-otp");
        }

        using (var csrfResponse = await client.GetAsync("auth/csrf", cancellationToken))
        {
            await EnsureSuccessAsync(csrfResponse, "auth/csrf");
            await using var stream = await csrfResponse.Content.ReadAsStreamAsync(cancellationToken);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            var csrfToken = document.RootElement.GetProperty("token").GetString()
                ?? throw new InvalidOperationException("Token CSRF public render-config QA tidak tersedia.");
            client.DefaultRequestHeaders.Add("Origin", ResolveHttpOrigin(frontendBaseUrl));
            client.DefaultRequestHeaders.Add("X-CSRF-TOKEN", csrfToken);
        }

        using var updateResponse = await client.PutAsync(
            "skpd-hero-settings",
            JsonBody(new
            {
                heroType = "slider",
                overlayOpacity = 0.2m,
                height = "360px",
                title,
                subtitle,
                videoUrl = (string?)null,
                isActive = true,
            }),
            cancellationToken);
        await EnsureSuccessAsync(updateResponse, "PUT /skpd-hero-settings");
    }

    private static async Task<PublicRenderSlideMutationResult> MutateHeroSlideThroughApiAsync(
        MySqlConnection connection,
        PublicRenderSeedInfo seed,
        string apiBaseUrl,
        string frontendBaseUrl,
        string otpHashKey,
        string title,
        CancellationToken cancellationToken)
    {
        var account = await SeedHeroQaAccountAsync(connection, seed.SkpdId, cancellationToken);
        var handler = new HttpClientHandler
        {
            CookieContainer = new CookieContainer(),
            UseCookies = true,
        };
        using var client = new HttpClient(handler)
        {
            BaseAddress = new Uri(EnsureTrailingSlash(apiBaseUrl)),
        };

        var otp = await SeedOtpAsync(connection, account.Email, otpHashKey, cancellationToken);
        using (var verifyResponse = await client.PostAsync(
                   "auth/verify-otp",
                   JsonBody(new { usernameOrEmail = account.Email, code = otp }),
                   cancellationToken))
        {
            await EnsureSuccessAsync(verifyResponse, "auth/verify-otp");
        }

        using (var csrfResponse = await client.GetAsync("auth/csrf", cancellationToken))
        {
            await EnsureSuccessAsync(csrfResponse, "auth/csrf");
            await using var stream = await csrfResponse.Content.ReadAsStreamAsync(cancellationToken);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            var csrfToken = document.RootElement.GetProperty("token").GetString()
                ?? throw new InvalidOperationException("Token CSRF public render-config QA tidak tersedia.");
            client.DefaultRequestHeaders.Add("Origin", ResolveHttpOrigin(frontendBaseUrl));
            client.DefaultRequestHeaders.Add("X-CSRF-TOKEN", csrfToken);
        }

        using var response = await client.PutAsync(
            $"skpd-hero-settings/slides/{seed.HeroSlideId}",
            JsonBody(new
            {
                heroSettingId = seed.HeroSettingId,
                imageUrl = GetHeroSlideImageUrl(seed.SkpdId),
                title,
                subtitle = HeroSlideSubtitle,
                buttonText = (string?)null,
                buttonUrl = (string?)null,
                buttonTarget = "_self",
                textAlign = "middle-center",
                sortOrder = 1,
                isActive = true,
            }),
            cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        return new PublicRenderSlideMutationResult((int)response.StatusCode, body);
    }

    private static async Task RestoreQaHeroFixtureAsync(
        MySqlConnection connection,
        PublicRenderConfigQaOptions options,
        PublicRenderSeedInfo seed,
        CancellationToken cancellationToken)
    {
        try
        {
            var slideRestore = await MutateHeroSlideThroughApiAsync(
                connection,
                seed,
                options.ApiBaseUrl,
                options.FrontendBaseUrl,
                options.OtpHashKey,
                HeroSlideMarker,
                cancellationToken);
            if (!slideRestore.IsSuccessStatusCode)
                throw new InvalidOperationException($"Restore slide gagal: {slideRestore.StatusCode}. {slideRestore.Body}");

            await MutateHeroThroughApiAsync(
                connection,
                seed,
                options.ApiBaseUrl,
                options.FrontendBaseUrl,
                options.OtpHashKey,
                HeroMarker,
                "QA render-config public smoke",
                cancellationToken);
        }
        catch
        {
            await RestoreQaHeroFixtureDirectAsync(connection, seed, CancellationToken.None);
        }
    }

    private static async Task RestoreQaHeroFixtureDirectAsync(
        MySqlConnection connection,
        PublicRenderSeedInfo seed,
        CancellationToken cancellationToken)
    {
        await ExecuteNonQueryAsync(
            connection,
            """
            UPDATE skpd_hero_settings
            SET hero_type = 'slider',
                overlay_opacity = 0.2,
                height = '360px',
                title = @parentTitle,
                subtitle = @parentSubtitle,
                background_image = NULL,
                video_url = NULL,
                is_active = 1,
                updated_at = UTC_TIMESTAMP()
            WHERE id = @heroSettingId
              AND skpd_id = @skpdId
            """,
            new Dictionary<string, object?>
            {
                ["@heroSettingId"] = seed.HeroSettingId,
                ["@skpdId"] = seed.SkpdId,
                ["@parentTitle"] = HeroMarker,
                ["@parentSubtitle"] = "QA render-config public smoke",
            },
            cancellationToken);

        await ExecuteNonQueryAsync(
            connection,
            """
            UPDATE skpd_hero_slides
            SET is_active = 0,
                sort_order = CASE WHEN sort_order = 1 THEN 2 ELSE sort_order END,
                updated_at = UTC_TIMESTAMP()
            WHERE hero_setting_id = @heroSettingId
              AND id <> @slideId
            """,
            new Dictionary<string, object?>
            {
                ["@heroSettingId"] = seed.HeroSettingId,
                ["@slideId"] = seed.HeroSlideId,
            },
            cancellationToken);

        await ExecuteNonQueryAsync(
            connection,
            """
            UPDATE skpd_hero_slides
            SET image_url = @imageUrl,
                title = @title,
                subtitle = @subtitle,
                button_text = NULL,
                button_url = NULL,
                button_target = '_self',
                text_align = 'middle-center',
                sort_order = 1,
                is_active = 1,
                updated_at = UTC_TIMESTAMP()
            WHERE id = @slideId
              AND hero_setting_id = @heroSettingId
            """,
            new Dictionary<string, object?>
            {
                ["@heroSettingId"] = seed.HeroSettingId,
                ["@slideId"] = seed.HeroSlideId,
                ["@imageUrl"] = GetHeroSlideImageUrl(seed.SkpdId),
                ["@title"] = HeroSlideMarker,
                ["@subtitle"] = HeroSlideSubtitle,
            },
            cancellationToken);
    }

    private static IReadOnlyList<PublicRenderSectionSnapshot> ExtractSections(JsonElement response)
    {
        var data = response.GetProperty("data");
        var sections = new List<PublicRenderSectionSnapshot>();
        foreach (var section in data.GetProperty("sections").EnumerateArray())
        {
            sections.Add(new PublicRenderSectionSnapshot(
                GetString(section, "sectionCode"),
                GetString(section, "title"),
                GetString(section, "rendererKey"),
                GetString(section, "dataSourceKey"),
                GetString(section, "sectionType"),
                GetInt(section, "sortOrder"),
                GetNullableInt(section, "limit"),
                !IsNull(section, "config"),
                !IsNull(section, "data")));
        }

        return sections;
    }

    private static JsonElement GetHeroSection(JsonElement response) =>
        response
            .GetProperty("data")
            .GetProperty("sections")
            .EnumerateArray()
            .First(item => GetString(item, "sectionCode") == HeroSection);

    private static string GetActiveSlideTitle(JsonElement heroSection)
    {
        var data = heroSection.GetProperty("data");
        if (!data.TryGetProperty("slides", out var slides) || slides.ValueKind != JsonValueKind.Array)
            return string.Empty;

        var slide = slides
            .EnumerateArray()
            .FirstOrDefault(item =>
                GetBool(item, "isActive")
                && GetInt(item, "sortOrder") == 1);
        return slide.ValueKind == JsonValueKind.Undefined
            ? string.Empty
            : GetString(slide, "title");
    }

    private static async Task<string> GetHeroSlideTitleAsync(
        MySqlConnection connection,
        int slideId,
        CancellationToken cancellationToken)
    {
        return await ExecuteScalarAsync<string?>(
                   connection,
                   "SELECT title FROM skpd_hero_slides WHERE id = @slideId LIMIT 1",
                   new Dictionary<string, object?> { ["@slideId"] = slideId },
                   cancellationToken)
               ?? string.Empty;
    }

    private static async Task<string> GetFixtureCleanupStatusAsync(
        MySqlConnection connection,
        PublicRenderSeedInfo seed,
        CancellationToken cancellationToken)
    {
        var status = await ExecuteScalarAsync<string?>(
            connection,
            """
            SELECT CASE
                WHEN h.hero_type = 'slider'
                 AND h.title = @parentTitle
                 AND h.subtitle = @parentSubtitle
                 AND h.is_active = 1
                 AND s.title = @slideTitle
                 AND s.subtitle = @slideSubtitle
                 AND s.image_url = @imageUrl
                 AND s.is_active = 1
                 AND s.sort_order = 1
                 AND (
                    SELECT COUNT(*)
                    FROM skpd_hero_slides active_slide
                    WHERE active_slide.hero_setting_id = h.id
                      AND active_slide.is_active = 1
                 ) = 1
                THEN 'restored'
                ELSE 'dirty'
            END AS status
            FROM skpd_hero_settings h
            INNER JOIN skpd_hero_slides s ON s.id = @slideId AND s.hero_setting_id = h.id
            WHERE h.id = @heroSettingId
              AND h.skpd_id = @skpdId
            LIMIT 1
            """,
            new Dictionary<string, object?>
            {
                ["@heroSettingId"] = seed.HeroSettingId,
                ["@skpdId"] = seed.SkpdId,
                ["@slideId"] = seed.HeroSlideId,
                ["@parentTitle"] = HeroMarker,
                ["@parentSubtitle"] = "QA render-config public smoke",
                ["@slideTitle"] = HeroSlideMarker,
                ["@slideSubtitle"] = HeroSlideSubtitle,
                ["@imageUrl"] = GetHeroSlideImageUrl(seed.SkpdId),
            },
            cancellationToken);

        return status ?? "missing";
    }

    private static void ValidateRenderConfig(
        JsonElement response,
        IReadOnlyList<PublicRenderSectionSnapshot> sections,
        FrontendRegistry registry,
        string publicHost,
        PublicRenderSeedInfo seed,
        string expectedHeroTitle,
        List<PublicRenderCheck> checks)
    {
        AddCheck(checks, "Response status", "success", GetString(response, "status"));
        var data = response.GetProperty("data");
        var tenant = data.GetProperty("tenant");
        var theme = data.GetProperty("theme");

        AddCheck(checks, "Tenant slug", seed.Slug, GetString(tenant, "slug"));
        AddCheck(checks, "Tenant active", "true", GetBool(tenant, "isActive").ToString().ToLowerInvariant());
        AddCheck(checks, "Theme template code", TemplateCode, GetString(theme, "templateCode"));

        var expectedOrder = new[] { TemplateFallbackSection, HeroSection, AboutSection, NewsSection };
        AddCheck(
            checks,
            "Section order",
            string.Join(", ", expectedOrder),
            string.Join(", ", sections.Select(section => section.SectionCode)));

        foreach (var expectedCode in expectedOrder)
        {
            var section = sections.FirstOrDefault(item => item.SectionCode == expectedCode);
            AddCheck(checks, $"Section exists: {expectedCode}", "present", section is null ? "missing" : "present");
        }

        foreach (var section in sections)
        {
            AddCheck(
                checks,
                $"Renderer registered: {section.SectionCode}",
                "registered",
                registry.Renderers.ContainsKey(section.RendererKey) ? "registered" : section.RendererKey);
            AddCheck(
                checks,
                $"Data source registered: {section.SectionCode}",
                "registered",
                registry.DataSources.Contains(section.DataSourceKey) ? "registered" : section.DataSourceKey);

            var allowed = registry.Renderers.TryGetValue(section.RendererKey, out var allowedDataSources)
                          && allowedDataSources.Contains(section.DataSourceKey);
            AddCheck(
                checks,
                $"Renderer/data-source pair: {section.SectionCode}",
                "allowed",
                allowed ? "allowed" : $"{section.RendererKey}/{section.DataSourceKey}");
        }

        var hero = data.GetProperty("sections").EnumerateArray().First(item => GetString(item, "sectionCode") == HeroSection);
        var about = data.GetProperty("sections").EnumerateArray().First(item => GetString(item, "sectionCode") == AboutSection);
        var news = data.GetProperty("sections").EnumerateArray().First(item => GetString(item, "sectionCode") == NewsSection);

        AddCheck(checks, "Hero parent title after backend cache invalidation", expectedHeroTitle, GetString(hero.GetProperty("data"), "title"));
        AddCheck(checks, "About config marker", AboutMarker, GetString(about.GetProperty("config"), "qaMarker"));
        AddCheck(
            checks,
            "News data shape",
            "array",
            news.TryGetProperty("data", out var newsData) && newsData.ValueKind == JsonValueKind.Array
                ? "array"
                : newsData.ValueKind.ToString());

        AddCheck(checks, "Public host under test", publicHost, publicHost);
    }

    private static async Task<PublicRenderBrowserResult> RunBrowserSmokeAsync(
        MySqlConnection connection,
        PublicRenderConfigQaOptions options,
        PublicRenderSeedInfo seed,
        List<PublicRenderCheck> checks,
        CancellationToken cancellationToken)
    {
        var port = options.ChromeDebugPort > 0 ? options.ChromeDebugPort : GetFreeTcpPort();
        var chromePath = ResolveChromePath(options.ChromePath);
        var profileDir = Path.Combine(Path.GetTempPath(), $"public-render-config-smoke-{Guid.NewGuid():N}");
        Directory.CreateDirectory(profileDir);

        using var chromeProcess = StartChrome(
            chromePath,
            port,
            profileDir,
            new[] { options.PublicHost, UnknownTenantDomain, InactiveTenantDomain, DeletedTenantDomain });
        try
        {
            await WaitForChromeAsync(port, cancellationToken);
            await using var cdp = await CdpClient.CreateAsync(port, cancellationToken);
            await cdp.SendAsync("Page.enable", cancellationToken: cancellationToken);
            await cdp.SendAsync("Runtime.enable", cancellationToken: cancellationToken);
            await cdp.SendAsync("Network.enable", cancellationToken: cancellationToken);
            await cdp.SendAsync("Network.clearBrowserCookies", cancellationToken: cancellationToken);
            await cdp.SendAsync(
                "Emulation.setDeviceMetricsOverride",
                new Dictionary<string, object?>
                {
                    ["width"] = ViewportWidth,
                    ["height"] = ViewportHeight,
                    ["deviceScaleFactor"] = 1,
                    ["mobile"] = false,
                },
                cancellationToken);

            await LoginBrowserSameOriginAsync(cdp, connection, options, seed, cancellationToken);
            var initialRevalidationTrigger = await TriggerNextRevalidationFromAdminHeroAsync(cdp, options, cancellationToken);
            AddCheck(
                checks,
                "Next.js initial browser cache revalidation trigger",
                "saved",
                initialRevalidationTrigger.Status);

            var url = BuildHostBasedUrl(options.FrontendBaseUrl, options.PublicHost, "/");
            await cdp.SendAsync("Network.setCacheDisabled", new Dictionary<string, object?> { ["cacheDisabled"] = true }, cancellationToken);
            var initialSlideHeading = await WaitForVisibleHeadingAfterFreshNavigationsAsync(
                cdp,
                url,
                HeroSlideMarker,
                TimeSpan.FromSeconds(30),
                cancellationToken);
            AddCheck(
                checks,
                "Initial active slide browser heading",
                "visible",
                initialSlideHeading.Visible ? "visible" : initialSlideHeading.Status);

            var slideMutation = await MutateHeroSlideThroughApiAsync(
                connection,
                seed,
                options.ApiBaseUrl,
                options.FrontendBaseUrl,
                options.OtpHashKey,
                CacheInvalidatedHeroSlideMarker,
                cancellationToken);
            AddCheck(
                checks,
                "Hero slide mutation response",
                "2xx",
                slideMutation.IsSuccessStatusCode
                    ? "2xx"
                    : $"{slideMutation.StatusCode}:{GetSanitizedApiFailureReason(slideMutation.Body)}");

            AddCheck(
                checks,
                "Active slide row after mutation",
                CacheInvalidatedHeroSlideMarker,
                await GetHeroSlideTitleAsync(connection, seed.HeroSlideId, cancellationToken));

            var postMutationRenderConfig = await FetchRenderConfigAsync(options.ApiBaseUrl, options.PublicHost, cancellationToken);
            AddCheck(
                checks,
                "Active slide title after backend render-config invalidation",
                CacheInvalidatedHeroSlideMarker,
                GetActiveSlideTitle(GetHeroSection(postMutationRenderConfig)));

            var revalidationTrigger = await TriggerNextRevalidationFromAdminHeroAsync(cdp, options, cancellationToken);
            AddCheck(
                checks,
                "Next.js browser cache revalidation trigger",
                "saved",
                revalidationTrigger.Status);

            var expectedTexts = new[]
            {
                TenantName,
                "QA Render Contract Section",
                AboutMarker,
                "QA Render News",
            };
            await cdp.SendAsync("Network.setCacheDisabled", new Dictionary<string, object?> { ["cacheDisabled"] = true }, cancellationToken);
            var finalSlideHeading = await WaitForVisibleHeadingAfterFreshNavigationsAsync(
                cdp,
                url,
                CacheInvalidatedHeroSlideMarker,
                TimeSpan.FromSeconds(30),
                cancellationToken);
            AddCheck(
                checks,
                "Active slide browser heading after revalidation",
                "visible",
                finalSlideHeading.Visible ? "visible" : finalSlideHeading.Status);

            var bodyText = await WaitForBodyTextAsync(cdp, expectedTexts, TimeSpan.FromSeconds(15), cancellationToken);
            var finalUrl = await EvaluateStringAsync(cdp, "location.href", cancellationToken);
            var finalHostname = await EvaluateStringAsync(cdp, "location.hostname", cancellationToken);
            var canonicalUrl = await EvaluateStringAsync(
                cdp,
                "document.querySelector('link[rel=\"canonical\"]')?.href || ''",
                cancellationToken);
            var openGraphUrl = await EvaluateStringAsync(
                cdp,
                "document.querySelector('meta[property=\"og:url\"]')?.content || ''",
                cancellationToken);
            var publicLinks = await EvaluateStringAsync(
                cdp,
                "JSON.stringify(Array.from(document.querySelectorAll('a')).map((item) => item.getAttribute('href') || ''))",
                cancellationToken);
            var screenshotPath = await SaveScreenshotAsync(cdp, options.ScreenshotDir, cancellationToken);

            var clickResult = await EvaluateStringAsync(
                cdp,
                """
                (() => {
                  const link = Array.from(document.querySelectorAll('a')).find((item) => {
                    const url = new URL(item.href, location.href);
                    return url.hostname === location.hostname && url.pathname === '/berita';
                  });
                  if (!link) return 'missing-news-link';
                  link.click();
                  return 'clicked';
                })()
                """,
                cancellationToken);
            if (clickResult != "clicked")
                throw new InvalidOperationException($"Gagal memicu client navigation tenant: {clickResult}.");
            await Task.Delay(4000, cancellationToken);
            var newsNavigationPath = NormalizePath(await EvaluateStringAsync(cdp, "location.href", cancellationToken));

            var missing = expectedTexts
                .Where(text => !bodyText.Contains(text, StringComparison.Ordinal))
                .ToArray();

            return new PublicRenderBrowserResult(
                url,
                NormalizePath(finalUrl),
                finalHostname,
                newsNavigationPath,
                canonicalUrl,
                openGraphUrl,
                publicLinks.Contains("/tenant-site", StringComparison.OrdinalIgnoreCase)
                    || canonicalUrl.Contains("/tenant-site", StringComparison.OrdinalIgnoreCase)
                    || openGraphUrl.Contains("/tenant-site", StringComparison.OrdinalIgnoreCase),
                screenshotPath,
                initialSlideHeading.Visible,
                finalSlideHeading.Visible,
                expectedTexts,
                missing);
        }
        finally
        {
            if (!options.KeepBrowser)
            {
                TryKill(chromeProcess);
                TryDelete(profileDir);
            }
        }
    }

    private static async Task LoginBrowserSameOriginAsync(
        CdpClient cdp,
        MySqlConnection connection,
        PublicRenderConfigQaOptions options,
        PublicRenderSeedInfo seed,
        CancellationToken cancellationToken)
    {
        var account = await SeedHeroQaAccountAsync(connection, seed.SkpdId, cancellationToken);
        await NavigateAndWaitAsync(cdp, options.FrontendBaseUrl, "/", 1000, cancellationToken);

        var csrfExpression = """
        (async () => {
          const result = { csrfStatus: 0, csrfToken: '', failureReason: '' };
          try {
            const csrf = await fetch('/api/v1/auth/csrf', { credentials: 'same-origin', cache: 'no-store' });
            result.csrfStatus = csrf.status;
            if (!csrf.ok) {
              result.failureReason = `csrf-${csrf.status}`;
              return result;
            }
            const csrfJson = await csrf.json();
            result.csrfToken = csrfJson.token || '';
            return result;
          } catch (error) {
            result.failureReason = `exception:${error && error.name ? error.name : 'Error'}`;
            return result;
          }
        })()
        """;

        var csrf = await EvaluateJsonAsync<PublicRenderCsrfResult>(cdp, csrfExpression, cancellationToken)
            ?? new PublicRenderCsrfResult(FailureReason: "csrf-result-empty");
        if (!string.IsNullOrWhiteSpace(csrf.FailureReason))
        {
            throw new InvalidOperationException(
                $"Browser same-origin CSRF gagal: {csrf.FailureReason}; csrf={csrf.CsrfStatus}.");
        }

        var otp = await SeedOtpAsync(connection, account.Email, options.OtpHashKey, cancellationToken);
        var verifyExpression = $$"""
        (async () => {
          const result = { verifyOtpStatus: 0, authMeStatus: 0, finalPath: location.pathname + location.search, failureReason: '' };
          try {
            const verify = await fetch('/api/v1/auth/verify-otp', {
              method: 'POST',
              credentials: 'same-origin',
              headers: { 'Content-Type': 'application/json', 'X-CSRF-TOKEN': {{JsonSerializer.Serialize(csrf.CsrfToken ?? string.Empty)}} },
              body: JSON.stringify({
                usernameOrEmail: {{JsonSerializer.Serialize(account.Email)}},
                code: {{JsonSerializer.Serialize(otp)}}
              })
            });
            result.verifyOtpStatus = verify.status;
            if (!verify.ok) {
              result.failureReason = `verify-otp-${verify.status}`;
              return result;
            }

            const me = await fetch('/api/v1/auth/me', { credentials: 'same-origin', cache: 'no-store' });
            result.authMeStatus = me.status;
            if (!me.ok) result.failureReason = `auth-me-${me.status}`;
            result.finalPath = location.pathname + location.search;
            return result;
          } catch (error) {
            result.failureReason = `exception:${error && error.name ? error.name : 'Error'}`;
            return result;
          }
        })()
        """;

        var verify = await EvaluateJsonAsync<PublicRenderVerifyResult>(cdp, verifyExpression, cancellationToken)
            ?? new PublicRenderVerifyResult(FailureReason: "verify-result-empty");
        if (!string.IsNullOrWhiteSpace(verify.FailureReason))
        {
            throw new InvalidOperationException(
                $"Browser same-origin OTP/auth check gagal: {verify.FailureReason}; verify={verify.VerifyOtpStatus}; authMe={verify.AuthMeStatus}; path={verify.FinalPath}.");
        }
    }

    private static async Task<PublicRenderSaveButtonResult> TriggerNextRevalidationFromAdminHeroAsync(
        CdpClient cdp,
        PublicRenderConfigQaOptions options,
        CancellationToken cancellationToken)
    {
        await NavigateAndWaitAsync(cdp, options.FrontendBaseUrl, "/admin/hero", 6000, cancellationToken);
        var sliderFormLoaded = await WaitForBodyTextContainsAsync(
            cdp,
            "Konten Slider",
            TimeSpan.FromSeconds(15),
            cancellationToken);
        if (!sliderFormLoaded)
        {
            return new PublicRenderSaveButtonResult(
                "slider-form-not-loaded",
                await EvaluateStringAsync(cdp, "location.pathname + location.search", cancellationToken),
                string.Empty,
                []);
        }

        var saveResult = await EvaluateJsonAsync<PublicRenderSaveButtonResult>(
            cdp,
            """
            (() => {
              const heading = Array.from(document.querySelectorAll('h1,h2,[role="heading"]'))
                .map((item) => (item.textContent || '').replace(/\s+/g, ' ').trim())
                .find(Boolean) || '';
              const buttons = Array.from(document.querySelectorAll('button'))
                .filter((button) => {
                  const rect = button.getBoundingClientRect();
                  const style = getComputedStyle(button);
                  return rect.width > 0 && rect.height > 0 && style.visibility !== 'hidden' && style.display !== 'none';
                })
                .map((button) => ({ element: button, text: (button.textContent || '').replace(/\s+/g, ' ').trim() }));
              const save = buttons.find((button) => /^(Simpan|Save)$/i.test(button.text))
                || buttons.find((button) => /(Simpan|Save)/i.test(button.text));
              if (!save) {
                return {
                  status: 'missing-save-button',
                  path: location.pathname + location.search,
                  heading,
                  buttons: buttons.map((button) => button.text).filter(Boolean).slice(0, 12)
                };
              }
              save.element.click();
              return {
                status: 'clicked',
                path: location.pathname + location.search,
                heading,
                buttons: buttons.map((button) => button.text).filter(Boolean).slice(0, 12)
              };
            })()
            """,
            cancellationToken)
            ?? new PublicRenderSaveButtonResult("empty", string.Empty, string.Empty, []);

        if (saveResult.Status == "clicked")
        {
            var saved = await WaitForBodyTextContainsAsync(
                cdp,
                "Hero settings berhasil disimpan.",
                TimeSpan.FromSeconds(15),
                cancellationToken);
            saveResult = saveResult with { Status = saved ? "saved" : "clicked-no-success-message" };
            await Task.Delay(5000, cancellationToken);
        }

        return saveResult;
    }

    private static async Task ValidateFrontendTenantRoutingAsync(
        PublicRenderConfigQaOptions options,
        List<PublicRenderCheck> checks,
        CancellationToken cancellationToken)
    {
        await AddFrontendStatusCheckAsync(options, checks, options.PublicHost, "/", HttpStatusCode.OK, "Known tenant homepage", cancellationToken);
        await AddFrontendStatusCheckAsync(options, checks, UnknownTenantDomain, "/", HttpStatusCode.NotFound, "Unknown tenant", cancellationToken);
        await AddFrontendStatusCheckAsync(options, checks, InactiveTenantDomain, "/", HttpStatusCode.NotFound, "Inactive tenant", cancellationToken);
        await AddFrontendStatusCheckAsync(options, checks, DeletedTenantDomain, "/", HttpStatusCode.NotFound, "Deleted tenant", cancellationToken);
        await AddFrontendStatusCheckAsync(options, checks, options.PublicHost, "/foo", HttpStatusCode.NotFound, "Unknown tenant path", cancellationToken);
        await AddFrontendStatusCheckAsync(options, checks, options.PublicHost, "/api/v1/auth/me", HttpStatusCode.NotFound, "Tenant API blocked", cancellationToken);
        await AddFrontendStatusCheckAsync(options, checks, options.PublicHost, $"/tenant-site/{options.PublicHost}", HttpStatusCode.NotFound, "Direct internal route blocked", cancellationToken);
    }

    private static async Task AddFrontendStatusCheckAsync(
        PublicRenderConfigQaOptions options,
        List<PublicRenderCheck> checks,
        string host,
        string path,
        HttpStatusCode expected,
        string label,
        CancellationToken cancellationToken)
    {
        using var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            ServerCertificateCustomValidationCallback = (request, _, _, errors) =>
                request.RequestUri?.IsLoopback == true
                || errors == System.Net.Security.SslPolicyErrors.None
        };
        using var client = new HttpClient(handler);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{options.FrontendBaseUrl.TrimEnd('/')}{path}");
        request.Headers.Host = host;
        using var response = await client.SendAsync(request, cancellationToken);
        AddCheck(checks, label, $"{(int)expected}", $"{(int)response.StatusCode}");
    }

    private static async Task<string> NavigateAndWaitAsync(
        CdpClient cdp,
        string frontendBaseUrl,
        string path,
        int waitMilliseconds,
        CancellationToken cancellationToken)
    {
        await cdp.SendAsync(
            "Page.navigate",
            new Dictionary<string, object?> { ["url"] = $"{frontendBaseUrl.TrimEnd('/')}{path}" },
            cancellationToken);
        await Task.Delay(waitMilliseconds, cancellationToken);

        var href = await EvaluateStringAsync(cdp, "location.href", cancellationToken);
        return NormalizePath(href);
    }

    private static async Task<string> EvaluateStringAsync(CdpClient cdp, string expression, CancellationToken cancellationToken)
    {
        var result = await cdp.SendAsync(
            "Runtime.evaluate",
            new Dictionary<string, object?>
            {
                ["expression"] = expression,
                ["returnByValue"] = true,
                ["awaitPromise"] = true,
            },
            cancellationToken);

        return result.GetProperty("result").GetProperty("value").GetString() ?? string.Empty;
    }

    private static async Task<string> WaitForBodyTextAsync(
        CdpClient cdp,
        IReadOnlyList<string> expectedTexts,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow.Add(timeout);
        var bodyText = string.Empty;

        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bodyText = await EvaluateStringAsync(
                cdp,
                "(document.body.textContent || '').replace(/\\s+/g, ' ').trim()",
                cancellationToken);
            if (expectedTexts.All(text => bodyText.Contains(text, StringComparison.Ordinal)))
                return bodyText;

            await Task.Delay(500, cancellationToken);
        }

        return bodyText;
    }

    private static async Task<bool> WaitForBodyTextContainsAsync(
        CdpClient cdp,
        string expectedText,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow.Add(timeout);

        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var bodyText = await EvaluateStringAsync(
                cdp,
                "(document.body.textContent || '').replace(/\\s+/g, ' ').trim()",
                cancellationToken);
            if (bodyText.Contains(expectedText, StringComparison.Ordinal))
                return true;

            await Task.Delay(500, cancellationToken);
        }

        return false;
    }

    private static async Task<PublicRenderHeadingResult> WaitForVisibleHeadingAsync(
        CdpClient cdp,
        string expectedText,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow.Add(timeout);
        PublicRenderHeadingResult? lastResult = null;

        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lastResult = await EvaluateJsonAsync<PublicRenderHeadingResult>(
                cdp,
                $$"""
                (() => {
                  const expected = {{JsonSerializer.Serialize(expectedText)}};
                  const headings = Array.from(document.querySelectorAll('h2'));
                  const exact = headings.filter((heading) => (heading.textContent || '').replace(/\s+/g, ' ').trim().includes(expected));
                  for (const heading of exact) {
                    const rect = heading.getBoundingClientRect();
                    const style = getComputedStyle(heading);
                    const ariaHiddenParent = heading.closest('[aria-hidden="true"]');
                    if (!ariaHiddenParent && rect.width > 0 && rect.height > 0 && style.visibility !== 'hidden' && style.display !== 'none') {
                      return { visible: true, status: 'visible', text: expected };
                    }
                  }
                  return {
                    visible: false,
                    status: exact.length > 0 ? 'matched-hidden-heading' : 'missing-heading',
                    text: exact[0] ? (exact[0].textContent || '').replace(/\s+/g, ' ').trim() : ''
                  };
                })()
                """,
                cancellationToken);

            if (lastResult?.Visible == true)
                return lastResult;

            await Task.Delay(500, cancellationToken);
        }

        return lastResult ?? new PublicRenderHeadingResult(false, "heading-check-empty", string.Empty);
    }

    private static async Task<PublicRenderHeadingResult> WaitForVisibleHeadingAfterFreshNavigationsAsync(
        CdpClient cdp,
        string url,
        string expectedText,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow.Add(timeout);
        PublicRenderHeadingResult? lastResult = null;

        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await cdp.SendAsync("Page.navigate", new Dictionary<string, object?> { ["url"] = url }, cancellationToken);
            await Task.Delay(1500, cancellationToken);

            var remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero) break;

            lastResult = await WaitForVisibleHeadingAsync(
                cdp,
                expectedText,
                remaining < TimeSpan.FromSeconds(5) ? remaining : TimeSpan.FromSeconds(5),
                cancellationToken);
            if (lastResult.Visible)
                return lastResult;

            await Task.Delay(1000, cancellationToken);
        }

        return lastResult ?? new PublicRenderHeadingResult(false, "heading-check-empty", string.Empty);
    }

    private static async Task<T?> EvaluateJsonAsync<T>(
        CdpClient cdp,
        string expression,
        CancellationToken cancellationToken)
    {
        var result = await cdp.SendAsync(
            "Runtime.evaluate",
            new Dictionary<string, object?>
            {
                ["expression"] = expression,
                ["returnByValue"] = true,
                ["awaitPromise"] = true,
            },
            cancellationToken);

        if (result.TryGetProperty("exceptionDetails", out var exceptionDetails))
            throw new InvalidOperationException($"Runtime.evaluate gagal: {exceptionDetails}");
        if (!result.TryGetProperty("result", out var runtimeResult)
            || !runtimeResult.TryGetProperty("value", out var value))
            throw new InvalidOperationException($"Runtime.evaluate tidak mengembalikan JSON value: {result}");
        return JsonSerializer.Deserialize<T>(value.GetRawText(), JsonOptions);
    }

    private static async Task<string> SaveScreenshotAsync(
        CdpClient cdp,
        string screenshotDir,
        CancellationToken cancellationToken)
    {
        var result = await cdp.SendAsync(
            "Page.captureScreenshot",
            new Dictionary<string, object?>
            {
                ["format"] = "png",
                ["captureBeyondViewport"] = false,
            },
            cancellationToken);
        var base64 = result.GetProperty("data").GetString()
            ?? throw new InvalidOperationException("Chrome tidak mengembalikan screenshot.");
        var path = Path.Combine(screenshotDir, "public-render-config-qa-render-contract.png");
        await File.WriteAllBytesAsync(path, Convert.FromBase64String(base64), cancellationToken);
        return Path.GetFullPath(path);
    }

    private static string BuildMarkdown(PublicRenderConfigQaReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Public Render Config QA");
        sb.AppendLine();
        sb.AppendLine($"Generated at: {report.GeneratedAt:yyyy-MM-dd HH:mm:ss zzz}");
        sb.AppendLine($"API: `{report.ApiBaseUrl}`");
        sb.AppendLine($"Frontend: `{report.FrontendBaseUrl}`");
        sb.AppendLine($"Public host: `{report.PublicHost}`");
        sb.AppendLine($"Driver: {report.Driver}");
        sb.AppendLine();
        sb.AppendLine("## Seed");
        sb.AppendLine();
        sb.AppendLine($"SKPD: `{report.Seed.SkpdId}` / `{report.Seed.Slug}` / `{report.Seed.TenantName}`");
        sb.AppendLine($"Template: `{report.Seed.TemplateId}` / `{TemplateCode}`");
        sb.AppendLine($"Hero setting: `{report.Seed.HeroSettingId}`");
        sb.AppendLine($"Active hero slide: `{report.Seed.HeroSlideId}`");
        sb.AppendLine();
        sb.AppendLine("## Checks");
        sb.AppendLine();
        sb.AppendLine("| Check | Expected | Actual | Result |");
        sb.AppendLine("| --- | --- | --- | --- |");
        foreach (var check in report.Checks)
        {
            sb.AppendLine($"| {EscapePipe(check.Label)} | `{EscapePipe(check.Expected)}` | `{EscapePipe(check.Actual)}` | {PassFail(check.Pass)} |");
        }

        sb.AppendLine();
        sb.AppendLine("## Sections");
        sb.AppendLine();
        sb.AppendLine("| Order | Code | Title | Renderer | Data source | Type | Config | Data |");
        sb.AppendLine("| --- | --- | --- | --- | --- | --- | --- | --- |");
        foreach (var section in report.Sections.OrderBy(item => item.SortOrder))
        {
            sb.AppendLine(
                $"| {section.SortOrder} | `{section.SectionCode}` | {EscapePipe(section.Title)} | `{section.RendererKey}` | `{section.DataSourceKey}` | `{section.SectionType}` | {BoolLabel(section.HasConfig)} | {BoolLabel(section.HasData)} |");
        }

        sb.AppendLine();
        sb.AppendLine("## Browser");
        sb.AppendLine();
        sb.AppendLine($"URL: `{report.Browser.Url}`");
        sb.AppendLine($"Final path: `{report.Browser.FinalPath}`");
        sb.AppendLine($"Final hostname: `{report.Browser.FinalHostname}`");
        sb.AppendLine($"Client navigation: `{report.Browser.NewsNavigationPath}`");
        sb.AppendLine($"Canonical: `{report.Browser.CanonicalUrl}`");
        sb.AppendLine($"Open Graph URL: `{report.Browser.OpenGraphUrl}`");
        sb.AppendLine($"Internal prefix leaked: `{report.Browser.InternalPrefixLeaked}`");
        sb.AppendLine($"Initial slide heading visible: `{report.Browser.InitialSlideHeadingVisible}`");
        sb.AppendLine($"Final slide heading visible: `{report.Browser.FinalSlideHeadingVisible}`");
        sb.AppendLine($"Screenshot: `{report.Browser.ScreenshotPath}`");
        sb.AppendLine($"Missing text: {(report.Browser.MissingTexts.Count == 0 ? "-" : string.Join(", ", report.Browser.MissingTexts))}");
        sb.AppendLine($"Result: {PassFail(report.Browser.Pass)}");

        return sb.ToString();
    }

    private static FrontendRegistry LoadFrontendRegistry(string frontendRoot)
    {
        var rendererPath = Path.Combine(frontendRoot, "lib", "section-renderer-options.ts");
        var dataSourcePath = Path.Combine(frontendRoot, "lib", "section-data-source-options.ts");
        var rendererSource = File.ReadAllText(rendererPath);
        var dataSourceSource = File.ReadAllText(dataSourcePath);

        var renderers = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in Regex.Matches(
                     rendererSource,
                     @"key:\s*""(?<key>[^""]+)""[\s\S]*?allowedDataSourceKeys:\s*\[(?<allowed>[^\]]*)\]",
                     RegexOptions.Multiline))
        {
            var key = match.Groups["key"].Value;
            var allowed = Regex.Matches(match.Groups["allowed"].Value, @"""(?<value>[^""]+)""")
                .Select(item => item.Groups["value"].Value)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            renderers[key] = allowed;
        }

        var dataSources = Regex.Matches(dataSourceSource, @"key:\s*""(?<key>[^""]+)""")
            .Select(match => match.Groups["key"].Value)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (renderers.Count == 0 || dataSources.Count == 0)
            throw new InvalidOperationException("Gagal membaca frontend renderer/data-source registry untuk QA.");

        return new FrontendRegistry(renderers, dataSources);
    }

    private static Process StartChrome(
        string chromePath,
        int port,
        string profileDir,
        IReadOnlyList<string> mappedHosts)
    {
        var psi = new ProcessStartInfo
        {
            FileName = chromePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
        };

        psi.ArgumentList.Add("--headless=new");
        psi.ArgumentList.Add($"--remote-debugging-port={port}");
        psi.ArgumentList.Add("--remote-allow-origins=*");
        psi.ArgumentList.Add("--disable-gpu");
        psi.ArgumentList.Add("--no-proxy-server");
        psi.ArgumentList.Add("--no-first-run");
        psi.ArgumentList.Add("--no-default-browser-check");
        psi.ArgumentList.Add("--hide-scrollbars");
        psi.ArgumentList.Add($"--host-resolver-rules={string.Join(',', mappedHosts.Select(host => $"MAP {host} 127.0.0.1"))}");
        psi.ArgumentList.Add($"--window-size={ViewportWidth},{ViewportHeight}");
        psi.ArgumentList.Add($"--user-data-dir={profileDir}");
        psi.ArgumentList.Add("about:blank");

        return Process.Start(psi)
            ?? throw new InvalidOperationException("Gagal menjalankan Chrome untuk public render-config smoke.");
    }

    private static async Task WaitForChromeAsync(int port, CancellationToken cancellationToken)
    {
        using var client = new HttpClient();
        var endpoint = $"http://127.0.0.1:{port}/json/version";
        var deadline = DateTimeOffset.UtcNow.AddSeconds(20);

        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var response = await client.GetAsync(endpoint, cancellationToken);
                if (response.IsSuccessStatusCode) return;
            }
            catch
            {
                // Chrome is still starting.
            }

            await Task.Delay(250, cancellationToken);
        }

        throw new InvalidOperationException($"Chrome CDP tidak siap pada port {port}.");
    }

    private static string ResolveChromePath(string? configuredPath)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            if (File.Exists(configuredPath)) return configuredPath;
            throw new FileNotFoundException("Chrome path tidak ditemukan.", configuredPath);
        }

        var candidates = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft", "Edge", "Application", "msedge.exe"),
        };

        var path = candidates.FirstOrDefault(File.Exists);
        if (path is not null) return path;

        throw new FileNotFoundException("Chrome atau Edge tidak ditemukan. Pakai opsi --chrome-path untuk menentukan executable browser.");
    }

    private static int GetFreeTcpPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static async Task<PublicRenderQaAccount> SeedHeroQaAccountAsync(
        MySqlConnection connection,
        int skpdId,
        CancellationToken cancellationToken)
    {
        const string permissionName = "manage_skpd_hero_settings";
        const string roleName = "QA_PublicRender_ManageHero";
        const string username = "qa_public_render_cache";
        const string email = "qa.public-render.cache@local.test";

        await EnsurePermissionAsync(connection, permissionName, "QA permission for public render-config cache invalidation", cancellationToken);
        var roleId = await EnsureRoleAsync(connection, skpdId, roleName, "QA role for public render-config cache invalidation", cancellationToken);
        await SetRolePermissionAsync(connection, roleId, permissionName, cancellationToken);

        var password = $"Qa!{Guid.NewGuid():N}a1";
        var passwordHash = BCrypt.Net.BCrypt.HashPassword(password, 12);
        var userId = await EnsureUserAsync(connection, skpdId, username, email, passwordHash, cancellationToken);
        await SetUserRoleAsync(connection, userId, roleId, cancellationToken);
        await RevokeRefreshTokensAsync(connection, userId, cancellationToken);

        return new PublicRenderQaAccount(username, email, password);
    }

    private static async Task EnsurePermissionAsync(
        MySqlConnection connection,
        string name,
        string description,
        CancellationToken cancellationToken)
    {
        await ExecuteNonQueryAsync(
            connection,
            """
            INSERT INTO permissions (name, description)
            VALUES (@name, @description)
            ON DUPLICATE KEY UPDATE description = @description
            """,
            new Dictionary<string, object?>
            {
                ["@name"] = name,
                ["@description"] = description,
            },
            cancellationToken);
    }

    private static async Task<int> EnsureRoleAsync(
        MySqlConnection connection,
        int skpdId,
        string name,
        string description,
        CancellationToken cancellationToken)
    {
        await ExecuteNonQueryAsync(
            connection,
            """
            INSERT INTO roles (skpd_id, name, description, created_at)
            SELECT @skpdId, @name, @description, UTC_TIMESTAMP()
            WHERE NOT EXISTS (
                SELECT 1 FROM roles WHERE skpd_id = @skpdId AND name = @name
            )
            """,
            new Dictionary<string, object?>
            {
                ["@skpdId"] = skpdId,
                ["@name"] = name,
                ["@description"] = description,
            },
            cancellationToken);

        await ExecuteNonQueryAsync(
            connection,
            "UPDATE roles SET description = @description WHERE skpd_id = @skpdId AND name = @name",
            new Dictionary<string, object?>
            {
                ["@skpdId"] = skpdId,
                ["@name"] = name,
                ["@description"] = description,
            },
            cancellationToken);

        return await ExecuteScalarAsync<int>(
            connection,
            "SELECT id FROM roles WHERE skpd_id = @skpdId AND name = @name LIMIT 1",
            new Dictionary<string, object?>
            {
                ["@skpdId"] = skpdId,
                ["@name"] = name,
            },
            cancellationToken);
    }

    private static async Task SetRolePermissionAsync(
        MySqlConnection connection,
        int roleId,
        string permissionName,
        CancellationToken cancellationToken)
    {
        await ExecuteNonQueryAsync(
            connection,
            "DELETE FROM role_permissions WHERE role_id = @roleId",
            new Dictionary<string, object?> { ["@roleId"] = roleId },
            cancellationToken);

        await ExecuteNonQueryAsync(
            connection,
            """
            INSERT INTO role_permissions (role_id, permission_id)
            SELECT @roleId, id FROM permissions WHERE name = @permissionName
            """,
            new Dictionary<string, object?>
            {
                ["@roleId"] = roleId,
                ["@permissionName"] = permissionName,
            },
            cancellationToken);
    }

    private static async Task<long> EnsureUserAsync(
        MySqlConnection connection,
        int skpdId,
        string username,
        string email,
        string passwordHash,
        CancellationToken cancellationToken)
    {
        await ExecuteNonQueryAsync(
            connection,
            """
            INSERT INTO users
                (skpd_id, username, email, password_hash, is_active, failed_login_attempt, lockout_until, last_failed_login, created_at, updated_at, deleted_at)
            VALUES
                (@skpdId, @username, @email, @passwordHash, 1, 0, NULL, NULL, UTC_TIMESTAMP(), UTC_TIMESTAMP(), NULL)
            ON DUPLICATE KEY UPDATE
                skpd_id = @skpdId,
                email = @email,
                password_hash = @passwordHash,
                is_active = 1,
                failed_login_attempt = 0,
                lockout_until = NULL,
                last_failed_login = NULL,
                deleted_at = NULL,
                updated_at = UTC_TIMESTAMP()
            """,
            new Dictionary<string, object?>
            {
                ["@skpdId"] = skpdId,
                ["@username"] = username,
                ["@email"] = email,
                ["@passwordHash"] = passwordHash,
            },
            cancellationToken);

        return await ExecuteScalarAsync<long>(
            connection,
            "SELECT id FROM users WHERE username = @username LIMIT 1",
            new Dictionary<string, object?> { ["@username"] = username },
            cancellationToken);
    }

    private static async Task SetUserRoleAsync(
        MySqlConnection connection,
        long userId,
        int roleId,
        CancellationToken cancellationToken)
    {
        await ExecuteNonQueryAsync(
            connection,
            "DELETE FROM user_roles WHERE user_id = @userId",
            new Dictionary<string, object?> { ["@userId"] = userId },
            cancellationToken);

        await ExecuteNonQueryAsync(
            connection,
            "INSERT INTO user_roles (user_id, role_id) VALUES (@userId, @roleId)",
            new Dictionary<string, object?>
            {
                ["@userId"] = userId,
                ["@roleId"] = roleId,
            },
            cancellationToken);
    }

    private static async Task RevokeRefreshTokensAsync(
        MySqlConnection connection,
        long userId,
        CancellationToken cancellationToken)
    {
        await ExecuteNonQueryAsync(
            connection,
            "UPDATE refresh_tokens SET revoked = 1 WHERE user_id = @userId",
            new Dictionary<string, object?> { ["@userId"] = userId },
            cancellationToken);
    }

    private static async Task<string> SeedOtpAsync(
        MySqlConnection connection,
        string email,
        string otpHashKey,
        CancellationToken cancellationToken)
    {
        await ExecuteNonQueryAsync(
            connection,
            """
            UPDATE otp_codes
            SET is_used = 1
            WHERE email = @email AND type = 'login' AND is_used = 0
            """,
            new Dictionary<string, object?> { ["@email"] = email },
            cancellationToken);

        var code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
        await ExecuteNonQueryAsync(
            connection,
            """
            INSERT INTO otp_codes (email, code, type, expires_at, is_used, failed_attempts, created_at)
            VALUES (@email, @codeHash, 'login', UTC_TIMESTAMP() + INTERVAL 5 MINUTE, 0, 0, UTC_TIMESTAMP())
            """,
            new Dictionary<string, object?>
            {
                ["@email"] = email,
                ["@codeHash"] = HashOtp(code, otpHashKey),
            },
            cancellationToken);
        return code;
    }

    private static string HashOtp(string code, string otpHashKey)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(otpHashKey));
        return $"hmac-sha256:{Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(code))).ToLowerInvariant()}";
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, string label)
    {
        if (response.IsSuccessStatusCode) return;

        var body = await response.Content.ReadAsStringAsync();
        throw new InvalidOperationException($"{label} gagal: {(int)response.StatusCode} {response.StatusCode}. {body}");
    }

    private static StringContent JsonBody<T>(T value)
    {
        return new StringContent(
            JsonSerializer.Serialize(value),
            Encoding.UTF8,
            "application/json");
    }

    private static string EnsureTrailingSlash(string value)
    {
        return value.EndsWith("/", StringComparison.Ordinal) ? value : $"{value}/";
    }

    private static string ResolveHttpOrigin(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || !string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new InvalidOperationException("FrontendBaseUrl harus berupa absolute HTTP(S) URL.");
        }

        return uri.GetLeftPart(UriPartial.Authority);
    }

    private static async Task<int> ExecuteNonQueryAsync(
        MySqlConnection connection,
        string sql,
        IReadOnlyDictionary<string, object?> parameters,
        CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        foreach (var parameter in parameters)
            cmd.Parameters.AddWithValue(parameter.Key, parameter.Value ?? DBNull.Value);
        return await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<T?> ExecuteScalarAsync<T>(
        MySqlConnection connection,
        string sql,
        IReadOnlyDictionary<string, object?> parameters,
        CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        foreach (var parameter in parameters)
            cmd.Parameters.AddWithValue(parameter.Key, parameter.Value ?? DBNull.Value);

        var value = await cmd.ExecuteScalarAsync(cancellationToken);
        if (value is null or DBNull) return default;
        return (T)Convert.ChangeType(value, Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T));
    }

    private static object CreateHtmlConfigSchema() => new
    {
        version = 1,
        fields = new[]
        {
            new
            {
                key = "html",
                label = "Konten HTML",
                type = "textarea",
                required = false,
            },
        },
    };

    private static object CreateLimitConfigSchema() => new
    {
        version = 1,
        fields = new[]
        {
            new
            {
                key = "limit",
                label = "Jumlah item",
                type = "number",
                required = false,
                defaultValue = 3,
            },
        },
    };

    private static string NormalizeHostToSlug(string host)
    {
        var trimmed = host.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(trimmed)) return DefaultSlug;
        return trimmed.Contains('.') ? DefaultSlug : trimmed;
    }

    private static void AddCheck(List<PublicRenderCheck> checks, string label, string expected, string actual)
    {
        checks.Add(new PublicRenderCheck(label, expected, actual, string.Equals(expected, actual, StringComparison.Ordinal)));
    }

    private static string GetString(JsonElement element, string property)
    {
        return element.TryGetProperty(property, out var value) && value.ValueKind != JsonValueKind.Null
            ? value.ToString()
            : string.Empty;
    }

    private static int GetInt(JsonElement element, string property)
    {
        return element.TryGetProperty(property, out var value)
               && value.ValueKind == JsonValueKind.Number
               && value.TryGetInt32(out var number)
            ? number
            : 0;
    }

    private static int? GetNullableInt(JsonElement element, string property)
    {
        return element.TryGetProperty(property, out var value)
               && value.ValueKind == JsonValueKind.Number
               && value.TryGetInt32(out var number)
            ? number
            : null;
    }

    private static bool GetBool(JsonElement element, string property)
    {
        return element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.True;
    }

    private static bool IsNull(JsonElement element, string property)
    {
        return !element.TryGetProperty(property, out var value)
               || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined;
    }

    private static string NormalizePath(string url)
    {
        return Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.AbsolutePath : url;
    }

    private static string BuildHostBasedUrl(string frontendBaseUrl, string hostname, string path)
    {
        var frontend = new Uri(frontendBaseUrl);
        var builder = new UriBuilder(frontend.Scheme, hostname, frontend.Port, path);
        return builder.Uri.AbsoluteUri;
    }

    private static string GetSanitizedApiFailureReason(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            var value = root.TryGetProperty("code", out var code)
                ? code.GetString()
                : root.TryGetProperty("message", out var message)
                    ? message.GetString()
                    : null;
            if (string.IsNullOrWhiteSpace(value)) return "request-rejected";
            return new string(value
                .Take(80)
                .Select(character => char.IsLetterOrDigit(character) || character is '-' or '_' ? character : '-')
                .ToArray());
        }
        catch (JsonException)
        {
            return "request-rejected";
        }
    }

    private static string EscapePipe(string value) => value.Replace("|", "\\|", StringComparison.Ordinal);
    private static string PassFail(bool value) => value ? "PASS" : "FAIL";
    private static string BoolLabel(bool value) => value ? "yes" : "no";

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch
        {
            // Best-effort cleanup only.
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Best-effort cleanup only.
        }
    }
}

internal sealed record FrontendRegistry(
    Dictionary<string, HashSet<string>> Renderers,
    HashSet<string> DataSources);
