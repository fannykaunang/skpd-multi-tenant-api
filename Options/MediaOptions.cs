using System.Net;

namespace skpd_multi_tenant_api.Options;

public sealed class MediaOptions
{
    public const string SectionName = "Media";
    public const long DefaultMaxImageBytes = 5 * 1024 * 1024;
    public const long DefaultMaxPdfBytes = 5 * 1024 * 1024;
    public const long HardMaxBytes = 50 * 1024 * 1024;

    public string PublicOrigin { get; set; } = string.Empty;
    public string StorageRoot { get; set; } = "wwwroot/uploads";
    public long MaxImageBytes { get; set; } = DefaultMaxImageBytes;
    public long MaxPdfBytes { get; set; } = DefaultMaxPdfBytes;
    public string[] LegacyAllowedHosts { get; set; } = [];
    public bool AllowLegacyExternalRead { get; set; }
    public bool AllowExternalWrite { get; set; }

    public void NormalizeAndValidate(IWebHostEnvironment environment)
    {
        var isProduction = environment.IsProduction();
        PublicOrigin = NormalizePublicOrigin(PublicOrigin, isProduction);
        StorageRoot = NormalizeStorageRoot(StorageRoot);
        MaxImageBytes = ValidateLimit(MaxImageBytes, nameof(MaxImageBytes));
        MaxPdfBytes = ValidateLimit(MaxPdfBytes, nameof(MaxPdfBytes));
        LegacyAllowedHosts = LegacyAllowedHosts
            .Select(NormalizeHost)
            .Where(static host => !string.IsNullOrWhiteSpace(host))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (isProduction && LegacyAllowedHosts.Any(IsLocalOrPrivateHost))
            throw new InvalidOperationException("Media:LegacyAllowedHosts tidak boleh berisi localhost/private host pada production.");
    }

    public string ResolvePhysicalPath(IWebHostEnvironment environment)
    {
        var root = StorageRoot.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
        if (Path.IsPathRooted(root))
            return Path.GetFullPath(root);

        return Path.GetFullPath(Path.Combine(environment.ContentRootPath, root));
    }

    private static string NormalizePublicOrigin(string value, bool isProduction)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            if (isProduction)
                throw new InvalidOperationException("Media:PublicOrigin atau MEDIA_ORIGIN wajib diisi pada production.");
            value = "http://localhost:5102";
        }

        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || uri.AbsolutePath != "/"
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment)
            || string.IsNullOrWhiteSpace(uri.Host))
        {
            throw new InvalidOperationException("Media:PublicOrigin harus absolute http(s) origin tanpa path/query/fragment.");
        }

        if (isProduction && uri.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException("Media:PublicOrigin wajib https pada production.");

        var host = NormalizeHost(uri.Host);
        if (isProduction && IsLocalOrPrivateHost(host))
            throw new InvalidOperationException("Media:PublicOrigin tidak boleh localhost/private host pada production.");

        var builder = new UriBuilder(uri.Scheme, host, uri.IsDefaultPort ? -1 : uri.Port);
        return builder.Uri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
    }

    private static string NormalizeStorageRoot(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidOperationException("Media:StorageRoot wajib diisi.");

        var trimmed = value.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeFile))
        {
            throw new InvalidOperationException("Media:StorageRoot harus path filesystem, bukan URL.");
        }

        var parts = trimmed.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Any(static part => part == "." || part == ".."))
            throw new InvalidOperationException("Media:StorageRoot tidak boleh mengandung traversal.");

        return trimmed.TrimEnd('\\', '/');
    }

    private static long ValidateLimit(long value, string name)
    {
        if (value <= 0 || value > HardMaxBytes)
            throw new InvalidOperationException($"Media:{name} harus positif dan maksimal {HardMaxBytes} bytes.");
        return value;
    }

    public static string NormalizeHost(string value)
    {
        var host = value.Trim().Trim('.').ToLowerInvariant();
        if (host.Contains(':') && host.Count(static c => c == ':') == 1)
            host = host.Split(':', 2)[0];
        return host;
    }

    public static bool IsLocalOrPrivateHost(string host)
    {
        host = NormalizeHost(host);
        if (host is "localhost" or "127.0.0.1" or "::1"
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!IPAddress.TryParse(host, out var ip))
            return false;

        if (IPAddress.IsLoopback(ip))
            return true;

        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return b[0] == 10
                   || (b[0] == 172 && b[1] is >= 16 and <= 31)
                   || (b[0] == 192 && b[1] == 168)
                   || (b[0] == 169 && b[1] == 254);
        }

        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            var bytes = ip.GetAddressBytes();
            return (bytes[0] & 0xfe) == 0xfc;
        }

        return false;
    }
}
