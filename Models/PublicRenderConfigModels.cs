using System.Text.Json;

namespace skpd_multi_tenant_api.Models;

public sealed class PublicRenderConfigResponse
{
    public PublicTenantDto Tenant { get; set; } = new();
    public PublicRenderThemeDto Theme { get; set; } = new();
    public List<PublicMenuItemDto> Navigation { get; set; } = [];
    public List<PublicRenderSectionDto> Sections { get; set; } = [];
}

public sealed class PublicTenantDto
{
    public int Id { get; set; }
    public string Kode { get; set; } = string.Empty;
    public string Nama { get; set; } = string.Empty;
    public string Slug { get; set; } = string.Empty;
    public string? Domain { get; set; }
    public string? LogoUrl { get; set; }
    public string? PrimaryColor { get; set; }
    public string? SecondaryColor { get; set; }
    public string? ThemeType { get; set; }
    public string? LayoutType { get; set; }
    public bool IsActive { get; set; }
}

public sealed class PublicRenderThemeDto
{
    public int? TemplateId { get; set; }
    public string? TemplateCode { get; set; }
    public string? TemplateName { get; set; }
    public string? PrimaryColor { get; set; }
    public string? SecondaryColor { get; set; }
    public string? FontFamily { get; set; }
    public string? HeaderStyle { get; set; }
    public string? FooterStyle { get; set; }
    public string? HeroLayout { get; set; }
    public string? CustomCss { get; set; }
}

public sealed class PublicMenuItemDto
{
    public int Id { get; set; }
    public int? ParentId { get; set; }
    public long? PageId { get; set; }
    public string? PageSlug { get; set; }
    public string? PageTitle { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public int SortOrder { get; set; }
    public bool IsActive { get; set; } = true;
    public List<PublicMenuItemDto> Children { get; set; } = [];
}

public sealed class PublicRenderSectionDto
{
    public int? Id { get; set; }
    public string SectionCode { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string RendererKey { get; set; } = "default_section";
    public string DataSourceKey { get; set; } = "custom";
    public string SectionType { get; set; } = "default";
    public int SortOrder { get; set; }
    public int? Limit { get; set; }
    public JsonElement? Config { get; set; }
    public object? Data { get; set; }
}

public sealed class PublicHeroSettingsDto
{
    public int Id { get; set; }
    public int SkpdId { get; set; }
    public string HeroType { get; set; } = "image";
    public string? Title { get; set; }
    public string? Subtitle { get; set; }
    public string? BackgroundImage { get; set; }
    public decimal OverlayOpacity { get; set; }
    public string Height { get; set; } = "500px";
    public string? VideoUrl { get; set; }
    public bool IsActive { get; set; }
    public List<PublicHeroSlideDto> Slides { get; set; } = [];
}

public sealed class PublicHeroSlideDto
{
    public int Id { get; set; }
    public int HeroSettingId { get; set; }
    public string ImageUrl { get; set; } = string.Empty;
    public string? Title { get; set; }
    public string? Subtitle { get; set; }
    public string? ButtonText { get; set; }
    public string? ButtonUrl { get; set; }
    public string ButtonTarget { get; set; } = "_self";
    public string TextAlign { get; set; } = "middle-center";
    public int SortOrder { get; set; }
    public bool IsActive { get; set; }
}

public sealed class PublicNewsItemDto
{
    public long Id { get; set; }
    public int SkpdId { get; set; }
    public string? SkpdNama { get; set; }
    public int? CategoryId { get; set; }
    public string? CategoryName { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Slug { get; set; } = string.Empty;
    public string? Excerpt { get; set; }
    public string? Content { get; set; }
    public string? ThumbnailUrl { get; set; }
    public string? Galeri { get; set; }
    public string Status { get; set; } = "published";
    public bool IsHighlight { get; set; }
    public bool IsCommented { get; set; }
    public DateTime? PublishedAt { get; set; }
    public long ViewCount { get; set; }
    public long? CreatedBy { get; set; }
    public string? CreatedByName { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public List<Tag> Tags { get; set; } = [];
}

public sealed class PublicMediaItemDto
{
    public long Id { get; set; }
    public int SkpdId { get; set; }
    public string? FileName { get; set; }
    public string? Title { get; set; }
    public string? Slug { get; set; }
    public string? Description { get; set; }
    public string? FilePath { get; set; }
    public string? FileType { get; set; }
    public int FileSize { get; set; }
    public DateTime CreatedAt { get; set; }
}

public sealed class PublicPageDto
{
    public long Id { get; set; }
    public int SkpdId { get; set; }
    public string? Title { get; set; }
    public string? Slug { get; set; }
    public string? Content { get; set; }
    public string Status { get; set; } = "published";
    public DateTime CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

public sealed class PublicContactDto
{
    public PublicTenantDto Tenant { get; set; } = new();
    public string? Email { get; set; }
    public string? NoTelepon { get; set; }
    public string? Whatsapp { get; set; }
    public string? Alamat { get; set; }
    public string? FacebookUrl { get; set; }
    public string? InstagramUrl { get; set; }
    public string? TwitterUrl { get; set; }
    public string? YoutubeUrl { get; set; }
    public string? TiktokUrl { get; set; }
}
