namespace skpd_multi_tenant_api.Options;

public sealed class TenantResolutionOptions
{
    public const string SectionName = "TenantResolution";

    public bool AllowDevelopmentSlugFallback { get; set; }
}
