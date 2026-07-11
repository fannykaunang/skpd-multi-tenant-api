namespace skpd_multi_tenant_api.Options;

public sealed class AppCorsOptions
{
    public const string SectionName = "Cors";

    public string[] AllowedOrigins { get; set; } = [];
}
