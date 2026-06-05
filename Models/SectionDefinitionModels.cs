using System.Text.Json;

namespace skpd_multi_tenant_api.Models;

public sealed class SectionDefinition
{
    public int Id { get; set; }
    public string SectionCode { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string RendererKey { get; set; } = string.Empty;
    public string DataSourceKey { get; set; } = string.Empty;
    public int? DefaultLimit { get; set; }
    public JsonElement? ConfigSchema { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

public sealed class CreateSectionDefinitionRequest
{
    public string SectionCode { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string RendererKey { get; set; } = string.Empty;
    public string DataSourceKey { get; set; } = string.Empty;
    public int? DefaultLimit { get; set; }
    public JsonElement? ConfigSchema { get; set; }
    public bool IsActive { get; set; } = true;
}

public sealed class UpdateSectionDefinitionRequest
{
    public string DisplayName { get; set; } = string.Empty;
    public string RendererKey { get; set; } = string.Empty;
    public string DataSourceKey { get; set; } = string.Empty;
    public int? DefaultLimit { get; set; }
    public JsonElement? ConfigSchema { get; set; }
    public bool IsActive { get; set; } = true;
}

public sealed class SectionDefinitionUsage
{
    public int SectionDefinitionId { get; set; }
    public string SectionCode { get; set; } = string.Empty;
    public int TemplateSectionCount { get; set; }
    public int SkpdSectionCount { get; set; }
    public bool IsUsed => TemplateSectionCount > 0 || SkpdSectionCount > 0;
    public List<SectionDefinitionUsageReference> TemplateSections { get; set; } = [];
    public List<SectionDefinitionUsageReference> SkpdSections { get; set; } = [];
}

public sealed class SectionDefinitionUsageReference
{
    public int Id { get; set; }
    public int OwnerId { get; set; }
    public string OwnerName { get; set; } = string.Empty;
    public string? OwnerCode { get; set; }
    public int SortOrder { get; set; }
    public bool? IsEnabled { get; set; }
}
