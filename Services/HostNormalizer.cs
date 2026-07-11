using System.Globalization;

namespace skpd_multi_tenant_api.Services;

public static class HostNormalizer
{
    private static readonly IdnMapping Idn = new();

    public static bool TryNormalize(string? rawHost, out string normalizedHost)
    {
        normalizedHost = string.Empty;
        var value = rawHost?.Trim();
        if (string.IsNullOrWhiteSpace(value) || value.Contains(','))
            return false;

        if (!value.Contains("://", StringComparison.Ordinal))
            value = $"http://{value}";

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || !string.IsNullOrEmpty(uri.UserInfo)
            || uri.AbsolutePath != "/"
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment))
        {
            return false;
        }

        var host = uri.Host.Trim().TrimEnd('.');
        if (string.IsNullOrWhiteSpace(host))
            return false;

        try
        {
            host = Idn.GetAscii(host).ToLowerInvariant();
        }
        catch (ArgumentException)
        {
            return false;
        }

        var hostType = Uri.CheckHostName(host);
        if (hostType is UriHostNameType.Unknown)
            return false;

        normalizedHost = host;
        return true;
    }
}
