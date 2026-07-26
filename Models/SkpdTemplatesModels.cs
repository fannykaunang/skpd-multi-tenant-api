using System.Text.Json;
using System.Text.Json.Serialization;

namespace skpd_multi_tenant_api.Models;

public sealed class SkpdTemplateSetting
{
    public int Id { get; set; }
    public int SkpdId { get; set; }
    public int TemplateId { get; set; }
    public string? PrimaryColor { get; set; }
    public string? SecondaryColor { get; set; }
    public string? FontFamily { get; set; }
    public string? HeaderStyle { get; set; }
    public string? FooterStyle { get; set; }
    public string? HeroLayout { get; set; }
    public string? CustomCss { get; set; }
    public string? CustomCssHash { get; set; }
    public int CustomCssVersion { get; set; }
    public DateTime? CustomCssUpdatedAt { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

public sealed class TemplateOption
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Code { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string? PreviewImage { get; set; }
    public bool IsActive { get; set; }
}

public class UpdateSkpdThemeRequest
{
    public int? SkpdId { get; set; }
    public int TemplateId { get; set; }
    public string? PrimaryColor { get; set; }
    public string? SecondaryColor { get; set; }
    public string? FontFamily { get; set; }
    public string? HeaderStyle { get; set; }
    public string? FooterStyle { get; set; }
    public string? HeroLayout { get; set; }
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtraFields { get; set; }
}

public sealed class LegacyUpsertSkpdTemplateRequest : UpdateSkpdThemeRequest;

public sealed class CustomCssRequest
{
    public int? SkpdId { get; set; }
    public string SourceCss { get; set; } = string.Empty;
}

public sealed class CustomCssValidationError
{
    public string Code { get; set; } = "custom_css_invalid";
    public string Message { get; set; } = "CSS tidak valid.";
    public int? Line { get; set; }
    public int? Column { get; set; }
    public string? Selector { get; set; }
    public string? Property { get; set; }
}

public sealed class CustomCssValidationSummary
{
    public int SourceBytes { get; set; }
    public int CompiledBytes { get; set; }
    public int RuleCount { get; set; }
    public int SelectorCount { get; set; }
    public int DeclarationCount { get; set; }
    public int MaxNestingDepth { get; set; }
    public List<string> Warnings { get; set; } = [];
}

public sealed class CustomCssValidationResult
{
    [JsonIgnore]
    public string SourceCss { get; set; } = string.Empty;
    public bool Valid { get; set; }
    public string? CompiledCss { get; set; }
    public string? CssHash { get; set; }
    public CustomCssValidationSummary Summary { get; set; } = new();
    public List<CustomCssValidationError> Errors { get; set; } = [];
}

public sealed class CustomCssCurrentResponse
{
    public int SkpdId { get; set; }
    public int TemplateId { get; set; }
    public string SourceCss { get; set; } = string.Empty;
    public int Version { get; set; }
    public string? CssHash { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public CustomCssValidationSummary? ValidationSummary { get; set; }
}

public sealed class CustomCssRevisionMetadata
{
    public long Id { get; set; }
    public int Version { get; set; }
    public string CssHash { get; set; } = string.Empty;
    public string Status { get; set; } = "published";
    public int SourceBytes { get; set; }
    public int CompiledBytes { get; set; }
    public long? CreatedBy { get; set; }
    public string? CreatedByName { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? PublishedAt { get; set; }
    public long? RolledBackFromId { get; set; }
}

public sealed class CustomCssPublishResult
{
    public bool NoChange { get; set; }
    public long? RevisionId { get; set; }
    public int SkpdId { get; set; }
    public int TemplateId { get; set; }
    public string Domain { get; set; } = string.Empty;
    public int Version { get; set; }
    public string CssHash { get; set; } = string.Empty;
    public CustomCssValidationSummary Summary { get; set; } = new();
    public long? RolledBackFromId { get; set; }
}
