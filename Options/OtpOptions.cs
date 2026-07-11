namespace skpd_multi_tenant_api.Options;

public sealed class OtpOptions
{
    public const string SectionName = "Otp";

    public int ExpiryMinutes { get; set; } = 5;
    public int MaxAttempts { get; set; } = 5;
    public string HashKey { get; set; } = string.Empty;
}
