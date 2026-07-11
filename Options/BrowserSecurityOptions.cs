namespace skpd_multi_tenant_api.Options;

public sealed class BrowserSecurityOptions
{
    public const string SectionName = "BrowserSecurity";

    public string MainOrigin { get; set; } = string.Empty;
}
