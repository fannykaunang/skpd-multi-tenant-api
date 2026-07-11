namespace skpd_multi_tenant_api.Options;

public sealed class RefreshTokenCompatibilityOptions
{
    public const string SectionName = "RefreshTokens";

    public DateTimeOffset PlaintextCompatibilityCutoffUtc { get; set; } =
        new(2026, 7, 19, 0, 0, 0, TimeSpan.Zero);
}
