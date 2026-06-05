using System.Text.Json;
using MySqlConnector;
using skpd_multi_tenant_api.Models;

namespace skpd_multi_tenant_api.Services;

public interface IPublicRenderConfigService
{
    Task<PublicRenderConfigResponse?> GetByHostAsync(string host, CancellationToken ct = default);
}

public sealed class PublicRenderConfigService(
    IMySqlConnectionFactory connectionFactory,
    IPublicRenderConfigCache cache)
    : IPublicRenderConfigService
{
    private const int DefaultSectionLimit = 6;
    private const int MaxSectionLimit = 50;

    public async Task<PublicRenderConfigResponse?> GetByHostAsync(string host, CancellationToken ct = default)
    {
        var normalizedHost = NormalizeHost(host);
        if (string.IsNullOrWhiteSpace(normalizedHost))
            return null;

        return await cache.GetOrCreateAsync(
            normalizedHost,
            token => BuildByHostAsync(normalizedHost, token),
            ct);
    }

    private async Task<PublicRenderConfigResponse?> BuildByHostAsync(string normalizedHost, CancellationToken ct)
    {
        await using var connection = await connectionFactory.CreateOpenConnectionAsync(ct);

        var tenant = await ResolveTenantAsync(connection, normalizedHost, ct);
        if (tenant is null)
            return null;

        var theme = await GetThemeAsync(connection, tenant, ct);
        var navigation = await GetNavigationAsync(connection, tenant.Id, ct);
        var sections = await GetMergedSectionsAsync(connection, tenant.Id, theme.TemplateId, ct);

        foreach (var section in sections)
        {
            section.Data = await GetSectionDataAsync(connection, tenant, section, ct);
        }

        return new PublicRenderConfigResponse
        {
            Tenant = tenant,
            Theme = theme,
            Navigation = navigation,
            Sections = sections
        };
    }

    private static async Task<PublicTenantDto?> ResolveTenantAsync(
        MySqlConnection connection,
        string host,
        CancellationToken ct)
    {
        var slugCandidate = GetSlugCandidate(host);

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT id, kode, nama, slug, domain, logo_url, primary_color,
                   secondary_color, theme_type, layout_type, is_active
            FROM skpd
            WHERE deleted_at IS NULL
              AND is_active = 1
              AND (
                    LOWER(domain) = @host
                    OR LOWER(slug) = @host
                    OR LOWER(slug) = @slugCandidate
                  )
            LIMIT 1
            """;
        cmd.Parameters.AddWithValue("@host", host);
        cmd.Parameters.AddWithValue("@slugCandidate", slugCandidate);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return null;

        return MapTenant(reader);
    }

    private static async Task<PublicRenderThemeDto> GetThemeAsync(
        MySqlConnection connection,
        PublicTenantDto tenant,
        CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT st.template_id,
                   t.id AS active_template_id,
                   t.code AS template_code,
                   t.name AS template_name,
                   st.primary_color,
                   st.secondary_color,
                   st.font_family,
                   st.header_style,
                   st.footer_style,
                   st.hero_layout,
                   st.custom_css
            FROM skpd_templates st
            LEFT JOIN templates t ON t.id = st.template_id AND t.is_active = 1
            WHERE st.skpd_id = @skpdId
            LIMIT 1
            """;
        cmd.Parameters.AddWithValue("@skpdId", tenant.Id);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return new PublicRenderThemeDto
            {
                PrimaryColor = tenant.PrimaryColor,
                SecondaryColor = tenant.SecondaryColor,
                HeaderStyle = "default",
                FooterStyle = "default",
                HeroLayout = tenant.LayoutType
            };
        }

        return new PublicRenderThemeDto
        {
            TemplateId = GetNullableInt(reader, "active_template_id"),
            TemplateCode = GetNullableString(reader, "template_code"),
            TemplateName = GetNullableString(reader, "template_name"),
            PrimaryColor = GetNullableString(reader, "primary_color") ?? tenant.PrimaryColor,
            SecondaryColor = GetNullableString(reader, "secondary_color") ?? tenant.SecondaryColor,
            FontFamily = GetNullableString(reader, "font_family"),
            HeaderStyle = GetNullableString(reader, "header_style") ?? "default",
            FooterStyle = GetNullableString(reader, "footer_style") ?? "default",
            HeroLayout = GetNullableString(reader, "hero_layout") ?? tenant.LayoutType,
            CustomCss = GetNullableString(reader, "custom_css")
        };
    }

    private static async Task<List<PublicMenuItemDto>> GetNavigationAsync(
        MySqlConnection connection,
        int skpdId,
        CancellationToken ct)
    {
        int? menuId;
        await using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = """
                SELECT id
                FROM menus
                WHERE skpd_id = @skpdId
                ORDER BY id ASC
                LIMIT 1
                """;
            cmd.Parameters.AddWithValue("@skpdId", skpdId);

            var rawId = await cmd.ExecuteScalarAsync(ct);
            menuId = rawId is null or DBNull ? null : Convert.ToInt32(rawId);
        }

        if (!menuId.HasValue)
            return [];

        var flatItems = new List<PublicMenuItemDto>();
        await using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = """
                SELECT mi.id, mi.parent_id, mi.page_id, mi.title, mi.url, mi.sort_order, mi.is_active,
                       p.slug AS page_slug, p.title AS page_title
                FROM menu_items mi
                LEFT JOIN pages p
                    ON p.id = mi.page_id
                   AND p.skpd_id = @skpdId
                   AND p.status = 'published'
                   AND p.deleted_at IS NULL
                WHERE mi.menu_id = @menuId
                  AND mi.is_active = 1
                ORDER BY mi.sort_order ASC, mi.id ASC
                """;
            cmd.Parameters.AddWithValue("@menuId", menuId.Value);
            cmd.Parameters.AddWithValue("@skpdId", skpdId);

            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var pageSlug = GetNullableString(reader, "page_slug");
                var rawUrl = GetNullableString(reader, "url");
                flatItems.Add(new PublicMenuItemDto
                {
                    Id = reader.GetInt32("id"),
                    ParentId = GetNullableInt(reader, "parent_id"),
                    PageId = GetNullableLong(reader, "page_id"),
                    PageSlug = pageSlug,
                    PageTitle = GetNullableString(reader, "page_title"),
                    Title = GetNullableString(reader, "title") ?? string.Empty,
                    Url = ResolveMenuUrl(rawUrl, pageSlug),
                    SortOrder = reader.GetInt32("sort_order"),
                    IsActive = reader.GetBoolean("is_active")
                });
            }
        }

        return BuildMenuTree(flatItems);
    }

    private static async Task<List<PublicRenderSectionDto>> GetMergedSectionsAsync(
        MySqlConnection connection,
        int skpdId,
        int? templateId,
        CancellationToken ct)
    {
        var drafts = new Dictionary<string, SectionDraft>(StringComparer.OrdinalIgnoreCase);

        if (templateId.HasValue)
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                SELECT ts.id, ts.section_code, ts.default_order,
                       sd.display_name, sd.renderer_key, sd.data_source_key,
                       sd.default_limit, sd.config_schema
                FROM template_sections ts
                INNER JOIN section_definitions sd
                    ON sd.section_code = ts.section_code
                   AND sd.is_active = 1
                WHERE ts.template_id = @templateId
                ORDER BY COALESCE(ts.default_order, 0), ts.id
                """;
            cmd.Parameters.AddWithValue("@templateId", templateId.Value);

            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var sectionCode = GetNullableString(reader, "section_code");
                if (string.IsNullOrWhiteSpace(sectionCode))
                    continue;

                var definition = MapSectionDefinition(reader, sectionCode);
                drafts[sectionCode] = new SectionDraft
                {
                    Id = null,
                    SectionCode = sectionCode,
                    Title = definition.DisplayName ?? sectionCode,
                    RendererKey = definition.RendererKey,
                    DataSourceKey = definition.DataSourceKey,
                    SectionType = "default",
                    SortOrder = GetNullableInt(reader, "default_order") ?? 0,
                    DefaultLimit = definition.DefaultLimit,
                    Config = null,
                    IsEnabled = true
                };
            }
        }

        await using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = """
                SELECT ss.id, ss.section_code, ss.section_type, ss.is_enabled,
                       ss.sort_order, ss.custom_title, ss.content_data,
                       sd.display_name, sd.renderer_key, sd.data_source_key,
                       sd.default_limit, sd.config_schema
                FROM skpd_sections ss
                LEFT JOIN section_definitions sd
                    ON sd.section_code = ss.section_code
                   AND sd.is_active = 1
                WHERE ss.skpd_id = @skpdId
                ORDER BY ss.sort_order, ss.id
                """;
            cmd.Parameters.AddWithValue("@skpdId", skpdId);

            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var sectionCode = GetNullableString(reader, "section_code");
                if (string.IsNullOrWhiteSpace(sectionCode))
                    continue;

                var definition = MapSectionDefinition(reader, sectionCode);
                var isEnabled = reader.GetBoolean("is_enabled");
                if (!isEnabled)
                {
                    drafts.Remove(sectionCode);
                    continue;
                }

                var existing = drafts.TryGetValue(sectionCode, out var current)
                    ? current
                    : new SectionDraft
                    {
                        SectionCode = sectionCode,
                        Title = definition.DisplayName ?? sectionCode,
                        RendererKey = definition.RendererKey,
                        DataSourceKey = definition.DataSourceKey,
                        SortOrder = 0,
                        SectionType = "default",
                        IsEnabled = true
                    };

                existing.Id = reader.GetInt32("id");
                existing.Title = GetNullableString(reader, "custom_title")
                                 ?? definition.DisplayName
                                 ?? existing.Title
                                 ?? sectionCode;
                existing.RendererKey = definition.RendererKey;
                existing.DataSourceKey = definition.DataSourceKey;
                existing.SectionType = GetNullableString(reader, "section_type") ?? "default";
                existing.SortOrder = GetNullableInt(reader, "sort_order") ?? existing.SortOrder;
                existing.DefaultLimit = definition.DefaultLimit ?? existing.DefaultLimit;
                existing.Config = ReadJson(reader, "content_data");
                existing.IsEnabled = true;

                drafts[sectionCode] = existing;
            }
        }

        return drafts.Values
            .Where(s => s.IsEnabled)
            .OrderBy(s => s.SortOrder)
            .ThenBy(s => s.SectionCode)
            .Select(s =>
            {
                var limit = ResolveLimit(s.Config, s.DefaultLimit);
                return new PublicRenderSectionDto
                {
                    Id = s.Id,
                    SectionCode = s.SectionCode,
                    Title = s.Title ?? s.SectionCode,
                    RendererKey = s.RendererKey,
                    DataSourceKey = s.DataSourceKey,
                    SectionType = s.SectionType,
                    SortOrder = s.SortOrder,
                    Limit = limit,
                    Config = s.Config
                };
            })
            .ToList();
    }

    private static async Task<object?> GetSectionDataAsync(
        MySqlConnection connection,
        PublicTenantDto tenant,
        PublicRenderSectionDto section,
        CancellationToken ct)
    {
        return section.DataSourceKey switch
        {
            "hero" => await GetHeroAsync(connection, tenant.Id, ct),
            "berita" => await GetNewsAsync(connection, tenant.Id, section.Limit ?? DefaultSectionLimit, ct),
            "galeri" => await GetGalleryAsync(connection, tenant.Id, section.Limit ?? 9, ct),
            "kontak" => await GetContactAsync(connection, tenant, ct),
            "pages" => await GetPagesAsync(connection, tenant.Id, section.Config, section.Limit ?? 1, ct),
            "agenda" => section.Config,
            "layanan" => section.Config,
            "custom" => section.Config,
            _ => section.Config
        };
    }

    private static async Task<PublicHeroSettingsDto?> GetHeroAsync(
        MySqlConnection connection,
        int skpdId,
        CancellationToken ct)
    {
        PublicHeroSettingsDto? hero;
        await using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = """
                SELECT id, skpd_id, hero_type, title, subtitle, background_image,
                       overlay_opacity, height, video_url, is_active
                FROM skpd_hero_settings
                WHERE skpd_id = @skpdId
                  AND is_active = 1
                LIMIT 1
                """;
            cmd.Parameters.AddWithValue("@skpdId", skpdId);

            await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct))
                return null;

            hero = new PublicHeroSettingsDto
            {
                Id = reader.GetInt32("id"),
                SkpdId = reader.GetInt32("skpd_id"),
                HeroType = GetNullableString(reader, "hero_type") ?? "image",
                Title = GetNullableString(reader, "title"),
                Subtitle = GetNullableString(reader, "subtitle"),
                BackgroundImage = GetNullableString(reader, "background_image"),
                OverlayOpacity = reader.GetDecimal("overlay_opacity"),
                Height = GetNullableString(reader, "height") ?? "500px",
                VideoUrl = GetNullableString(reader, "video_url"),
                IsActive = reader.GetBoolean("is_active")
            };
        }

        await using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = """
                SELECT id, hero_setting_id, image_url, title, subtitle,
                       button_text, button_url, button_target, text_align,
                       sort_order, is_active
                FROM skpd_hero_slides
                WHERE hero_setting_id = @heroSettingId
                  AND is_active = 1
                ORDER BY sort_order ASC, id ASC
                """;
            cmd.Parameters.AddWithValue("@heroSettingId", hero.Id);

            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                hero.Slides.Add(new PublicHeroSlideDto
                {
                    Id = reader.GetInt32("id"),
                    HeroSettingId = reader.GetInt32("hero_setting_id"),
                    ImageUrl = GetNullableString(reader, "image_url") ?? string.Empty,
                    Title = GetNullableString(reader, "title"),
                    Subtitle = GetNullableString(reader, "subtitle"),
                    ButtonText = GetNullableString(reader, "button_text"),
                    ButtonUrl = GetNullableString(reader, "button_url"),
                    ButtonTarget = GetNullableString(reader, "button_target") ?? "_self",
                    TextAlign = GetNullableString(reader, "text_align") ?? "middle-center",
                    SortOrder = reader.GetInt32("sort_order"),
                    IsActive = reader.GetBoolean("is_active")
                });
            }
        }

        return hero;
    }

    private static async Task<List<PublicNewsItemDto>> GetNewsAsync(
        MySqlConnection connection,
        int skpdId,
        int limit,
        CancellationToken ct)
    {
        limit = ClampLimit(limit);

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT b.id, b.skpd_id, s.nama AS skpd_nama, b.category_id,
                   c.name AS category_name, b.title, b.slug, b.excerpt,
                   b.content, b.thumbnail_url, b.galeri, b.status,
                   b.is_highlight, b.is_commented, b.published_at,
                   b.view_count, b.created_by, u.username AS created_by_name,
                   b.created_at, b.updated_at
            FROM berita b
            LEFT JOIN skpd s ON s.id = b.skpd_id
            LEFT JOIN users u ON u.id = b.created_by
            LEFT JOIN categories c ON c.id = b.category_id
            WHERE b.skpd_id = @skpdId
              AND b.deleted_at IS NULL
              AND b.status = 'published'
            ORDER BY COALESCE(b.published_at, b.created_at) DESC, b.id DESC
            LIMIT @limit
            """;
        cmd.Parameters.AddWithValue("@skpdId", skpdId);
        cmd.Parameters.AddWithValue("@limit", limit);

        var items = new List<PublicNewsItemDto>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            items.Add(new PublicNewsItemDto
            {
                Id = reader.GetInt64("id"),
                SkpdId = reader.GetInt32("skpd_id"),
                SkpdNama = GetNullableString(reader, "skpd_nama"),
                CategoryId = GetNullableInt(reader, "category_id"),
                CategoryName = GetNullableString(reader, "category_name"),
                Title = GetNullableString(reader, "title") ?? string.Empty,
                Slug = GetNullableString(reader, "slug") ?? string.Empty,
                Excerpt = GetNullableString(reader, "excerpt"),
                Content = GetNullableString(reader, "content"),
                ThumbnailUrl = GetNullableString(reader, "thumbnail_url"),
                Galeri = GetNullableString(reader, "galeri"),
                Status = GetNullableString(reader, "status") ?? "published",
                IsHighlight = reader.GetBoolean("is_highlight"),
                IsCommented = reader.GetBoolean("is_commented"),
                PublishedAt = GetNullableDateTime(reader, "published_at"),
                ViewCount = reader.GetInt64("view_count"),
                CreatedBy = GetNullableLong(reader, "created_by"),
                CreatedByName = GetNullableString(reader, "created_by_name"),
                CreatedAt = reader.GetDateTime("created_at"),
                UpdatedAt = GetNullableDateTime(reader, "updated_at")
            });
        }

        return items;
    }

    private static async Task<List<PublicMediaItemDto>> GetGalleryAsync(
        MySqlConnection connection,
        int skpdId,
        int limit,
        CancellationToken ct)
    {
        limit = ClampLimit(limit);

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT id, skpd_id, file_name, title, slug, description,
                   file_path, file_type, file_size, created_at
            FROM media
            WHERE skpd_id = @skpdId
              AND deleted_at IS NULL
              AND (
                    file_type LIKE 'image/%'
                    OR LOWER(file_type) IN ('image', 'jpg', 'jpeg', 'png', 'webp', 'gif')
                  )
            ORDER BY created_at DESC, id DESC
            LIMIT @limit
            """;
        cmd.Parameters.AddWithValue("@skpdId", skpdId);
        cmd.Parameters.AddWithValue("@limit", limit);

        var items = new List<PublicMediaItemDto>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            items.Add(new PublicMediaItemDto
            {
                Id = reader.GetInt64("id"),
                SkpdId = reader.GetInt32("skpd_id"),
                FileName = GetNullableString(reader, "file_name"),
                Title = GetNullableString(reader, "title"),
                Slug = GetNullableString(reader, "slug"),
                Description = GetNullableString(reader, "description"),
                FilePath = GetNullableString(reader, "file_path"),
                FileType = GetNullableString(reader, "file_type"),
                FileSize = GetNullableInt(reader, "file_size") ?? 0,
                CreatedAt = reader.GetDateTime("created_at")
            });
        }

        return items;
    }

    private static async Task<PublicContactDto> GetContactAsync(
        MySqlConnection connection,
        PublicTenantDto tenant,
        CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT email, no_telepon, whatsapp, alamat, facebook_url,
                   instagram_url, twitter_url, youtube_url, tiktok_url
            FROM settings
            WHERE id = 1
            LIMIT 1
            """;

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return new PublicContactDto { Tenant = tenant };
        }

        return new PublicContactDto
        {
            Tenant = tenant,
            Email = GetNullableString(reader, "email"),
            NoTelepon = GetNullableString(reader, "no_telepon"),
            Whatsapp = GetNullableString(reader, "whatsapp"),
            Alamat = GetNullableString(reader, "alamat"),
            FacebookUrl = GetNullableString(reader, "facebook_url"),
            InstagramUrl = GetNullableString(reader, "instagram_url"),
            TwitterUrl = GetNullableString(reader, "twitter_url"),
            YoutubeUrl = GetNullableString(reader, "youtube_url"),
            TiktokUrl = GetNullableString(reader, "tiktok_url")
        };
    }

    private static async Task<object?> GetPagesAsync(
        MySqlConnection connection,
        int skpdId,
        JsonElement? config,
        int limit,
        CancellationToken ct)
    {
        limit = ClampLimit(limit);
        var slug = GetStringConfig(config, "pageSlug") ?? GetStringConfig(config, "slug");

        await using var cmd = connection.CreateCommand();
        if (!string.IsNullOrWhiteSpace(slug))
        {
            cmd.CommandText = """
                SELECT id, skpd_id, title, slug, content, status, created_at, updated_at
                FROM pages
                WHERE skpd_id = @skpdId
                  AND slug = @slug
                  AND status = 'published'
                  AND deleted_at IS NULL
                LIMIT 1
                """;
            cmd.Parameters.AddWithValue("@slug", slug);
        }
        else
        {
            cmd.CommandText = """
                SELECT id, skpd_id, title, slug, content, status, created_at, updated_at
                FROM pages
                WHERE skpd_id = @skpdId
                  AND status = 'published'
                  AND deleted_at IS NULL
                ORDER BY created_at DESC, id DESC
                LIMIT @limit
                """;
            cmd.Parameters.AddWithValue("@limit", limit);
        }
        cmd.Parameters.AddWithValue("@skpdId", skpdId);

        var pages = new List<PublicPageDto>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            pages.Add(new PublicPageDto
            {
                Id = reader.GetInt64("id"),
                SkpdId = reader.GetInt32("skpd_id"),
                Title = GetNullableString(reader, "title"),
                Slug = GetNullableString(reader, "slug"),
                Content = GetNullableString(reader, "content"),
                Status = GetNullableString(reader, "status") ?? "published",
                CreatedAt = reader.GetDateTime("created_at"),
                UpdatedAt = GetNullableDateTime(reader, "updated_at")
            });
        }

        return limit == 1 ? pages.FirstOrDefault() : pages;
    }

    private static PublicTenantDto MapTenant(MySqlDataReader reader) => new()
    {
        Id = reader.GetInt32("id"),
        Kode = GetNullableString(reader, "kode") ?? string.Empty,
        Nama = GetNullableString(reader, "nama") ?? string.Empty,
        Slug = GetNullableString(reader, "slug") ?? string.Empty,
        Domain = GetNullableString(reader, "domain"),
        LogoUrl = GetNullableString(reader, "logo_url"),
        PrimaryColor = GetNullableString(reader, "primary_color"),
        SecondaryColor = GetNullableString(reader, "secondary_color"),
        ThemeType = GetNullableString(reader, "theme_type"),
        LayoutType = GetNullableString(reader, "layout_type"),
        IsActive = reader.GetBoolean("is_active")
    };

    private static SectionDefinition MapSectionDefinition(MySqlDataReader reader, string sectionCode)
    {
        return new SectionDefinition
        {
            SectionCode = sectionCode,
            DisplayName = GetNullableString(reader, "display_name"),
            RendererKey = GetNullableString(reader, "renderer_key") ?? "default_section",
            DataSourceKey = GetNullableString(reader, "data_source_key") ?? "custom",
            DefaultLimit = GetNullableInt(reader, "default_limit"),
            ConfigSchema = ReadJson(reader, "config_schema")
        };
    }

    private static List<PublicMenuItemDto> BuildMenuTree(IReadOnlyList<PublicMenuItemDto> flatItems)
    {
        var map = flatItems.ToDictionary(item => item.Id);
        var roots = new List<PublicMenuItemDto>();

        foreach (var item in flatItems)
        {
            if (item.ParentId.HasValue && map.TryGetValue(item.ParentId.Value, out var parent))
            {
                parent.Children.Add(item);
            }
            else
            {
                roots.Add(item);
            }
        }

        SortMenuTree(roots);
        return roots;
    }

    private static void SortMenuTree(List<PublicMenuItemDto> items)
    {
        items.Sort(static (a, b) => a.SortOrder.CompareTo(b.SortOrder));
        foreach (var item in items)
        {
            SortMenuTree(item.Children);
        }
    }

    private static string ResolveMenuUrl(string? rawUrl, string? pageSlug)
    {
        if (!string.IsNullOrWhiteSpace(pageSlug))
            return $"/halaman/{pageSlug}";

        if (string.IsNullOrWhiteSpace(rawUrl))
            return "#";

        return rawUrl.Trim();
    }

    private static int? ResolveLimit(JsonElement? config, int? defaultLimit)
    {
        var configuredLimit =
            GetIntConfig(config, "limit")
            ?? GetIntConfig(config, "pageSize")
            ?? GetIntConfig(config, "take");

        var value = configuredLimit ?? defaultLimit;
        return value.HasValue ? ClampLimit(value.Value) : null;
    }

    private static int ClampLimit(int value) => Math.Clamp(value, 1, MaxSectionLimit);

    private static string NormalizeHost(string host)
    {
        var value = host.Trim().ToLowerInvariant();
        if (value.Contains(',', StringComparison.Ordinal))
            value = value.Split(',', 2)[0].Trim();

        if (Uri.TryCreate(value, UriKind.Absolute, out var uri))
            value = uri.Host;

        var slashIndex = value.IndexOf('/', StringComparison.Ordinal);
        if (slashIndex >= 0)
            value = value[..slashIndex];

        var portIndex = value.LastIndexOf(':');
        if (portIndex > -1 && value.Count(c => c == ':') == 1)
            value = value[..portIndex];

        return value.Trim().Trim('.');
    }

    private static string GetSlugCandidate(string host)
    {
        var firstDot = host.IndexOf('.', StringComparison.Ordinal);
        return firstDot > 0 ? host[..firstDot] : host;
    }

    private static JsonElement? ReadJson(MySqlDataReader reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        if (reader.IsDBNull(ordinal))
            return null;

        var rawJson = reader.GetString(ordinal);
        if (string.IsNullOrWhiteSpace(rawJson))
            return null;

        try
        {
            using var document = JsonDocument.Parse(rawJson);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? GetStringConfig(JsonElement? config, string propertyName)
    {
        if (config is not { ValueKind: JsonValueKind.Object } value)
            return null;

        if (!value.TryGetProperty(propertyName, out var property))
            return null;

        return property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;
    }

    private static int? GetIntConfig(JsonElement? config, string propertyName)
    {
        if (config is not { ValueKind: JsonValueKind.Object } value)
            return null;

        if (!value.TryGetProperty(propertyName, out var property))
            return null;

        if (property.ValueKind == JsonValueKind.Number && property.TryGetInt32(out var number))
            return number;

        if (property.ValueKind == JsonValueKind.String
            && int.TryParse(property.GetString(), out number))
            return number;

        return null;
    }

    private static string? GetNullableString(MySqlDataReader reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
    }

    private static int? GetNullableInt(MySqlDataReader reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? null : reader.GetInt32(ordinal);
    }

    private static long? GetNullableLong(MySqlDataReader reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? null : reader.GetInt64(ordinal);
    }

    private static DateTime? GetNullableDateTime(MySqlDataReader reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? null : reader.GetDateTime(ordinal);
    }

    private sealed class SectionDefinition
    {
        public string SectionCode { get; set; } = string.Empty;
        public string? DisplayName { get; set; }
        public string RendererKey { get; set; } = "default_section";
        public string DataSourceKey { get; set; } = "custom";
        public int? DefaultLimit { get; set; }
        public JsonElement? ConfigSchema { get; set; }
    }

    private sealed class SectionDraft
    {
        public int? Id { get; set; }
        public string SectionCode { get; set; } = string.Empty;
        public string? Title { get; set; }
        public string RendererKey { get; set; } = "default_section";
        public string DataSourceKey { get; set; } = "custom";
        public string SectionType { get; set; } = "default";
        public int SortOrder { get; set; }
        public int? DefaultLimit { get; set; }
        public JsonElement? Config { get; set; }
        public bool IsEnabled { get; set; } = true;
    }
}
