using Microsoft.Extensions.Options;
using skpd_multi_tenant_api.Models;
using skpd_multi_tenant_api.Options;

namespace skpd_multi_tenant_api.Services;

public enum MediaUrlKind
{
    Empty,
    RelativeCanonical,
    RelativeLegacy,
    MediaOriginAbsolute,
    AllowedLegacyExternal,
    ArbitraryExternal,
    Unsafe
}

public sealed record MediaUrlClassification(MediaUrlKind Kind, string? StoragePath, string? PublicUrl, string? Host);

public interface IMediaUrlPolicy
{
    MediaUrlClassification Classify(string? value);
    string? ResolvePublicMediaUrl(string? value);
    string NormalizeNewStoragePath(string value);
    string PublicOrigin { get; }
}

public sealed class MediaUrlPolicy(IOptions<MediaOptions> options) : IMediaUrlPolicy
{
    private readonly MediaOptions _options = options.Value;

    public string PublicOrigin => _options.PublicOrigin;

    public MediaUrlClassification Classify(string? value)
    {
        var raw = value?.Trim();
        if (string.IsNullOrWhiteSpace(raw))
            return new(MediaUrlKind.Empty, null, null, null);

        var decoded = DecodeSafely(raw);
        if (string.IsNullOrWhiteSpace(decoded) || IsUnsafeStoredValue(decoded))
            return new(MediaUrlKind.Unsafe, null, null, null);

        if (decoded.StartsWith("/uploads/", StringComparison.Ordinal))
        {
            var normalizedPath = NormalizeNewCanonicalPath(decoded);
            if (normalizedPath is not null)
                return new(MediaUrlKind.RelativeCanonical, normalizedPath, $"{_options.PublicOrigin}{normalizedPath}", null);

            normalizedPath = NormalizeLegacyUploadsPath(decoded);
            return normalizedPath is null
                ? new(MediaUrlKind.Unsafe, null, null, null)
                : new(MediaUrlKind.RelativeLegacy, normalizedPath, $"{_options.PublicOrigin}{normalizedPath}", null);
        }

        if (decoded.StartsWith("/", StringComparison.Ordinal))
            return new(MediaUrlKind.Unsafe, null, null, null);

        if (!Uri.TryCreate(decoded, UriKind.Absolute, out var uri))
            return new(MediaUrlKind.Unsafe, null, null, null);

        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            return new(MediaUrlKind.Unsafe, null, null, uri.Host);

        if (uri.UserInfo.Length > 0 || IsInternalTenantPath(uri.AbsolutePath))
            return new(MediaUrlKind.Unsafe, null, null, uri.Host);

        var host = MediaOptions.NormalizeHost(uri.Host);
        if (MediaOptions.IsLocalOrPrivateHost(host) || IsApiInternalHost(host))
            return new(MediaUrlKind.Unsafe, null, null, host);

        var publicOrigin = new Uri(_options.PublicOrigin);
        if (string.Equals(host, MediaOptions.NormalizeHost(publicOrigin.Host), StringComparison.OrdinalIgnoreCase))
        {
            var path = NormalizeNewCanonicalPath(uri.AbsolutePath) ?? NormalizeLegacyUploadsPath(uri.AbsolutePath);
            return path is null
                ? new(MediaUrlKind.Unsafe, null, null, host)
                : new(MediaUrlKind.MediaOriginAbsolute, path, $"{_options.PublicOrigin}{path}", host);
        }

        if (_options.AllowLegacyExternalRead
            && _options.LegacyAllowedHosts.Any(allowed => string.Equals(allowed, host, StringComparison.OrdinalIgnoreCase)))
        {
            return new(MediaUrlKind.AllowedLegacyExternal, null, uri.ToString(), host);
        }

        return new(MediaUrlKind.ArbitraryExternal, null, null, host);
    }

    public string? ResolvePublicMediaUrl(string? value)
    {
        var classification = Classify(value);
        return classification.Kind is MediaUrlKind.RelativeCanonical
            or MediaUrlKind.RelativeLegacy
            or MediaUrlKind.MediaOriginAbsolute
            or MediaUrlKind.AllowedLegacyExternal
            ? classification.PublicUrl
            : null;
    }

    public string NormalizeNewStoragePath(string value)
    {
        var classification = Classify(value);
        if (classification.Kind != MediaUrlKind.RelativeCanonical || classification.StoragePath is null)
            throw new MediaValidationException("invalid_media_path", "Path media tidak valid.");
        return classification.StoragePath;
    }

    internal static string? NormalizeNewCanonicalPath(string value)
    {
        var parts = NormalizeUploadsParts(value);
        if (parts is null)
            return null;
        if (parts.Length < 5 || !string.Equals(parts[0], "uploads", StringComparison.Ordinal))
            return null;
        if (!int.TryParse(parts[1], out var skpdId) || skpdId <= 0)
            return null;
        if (!int.TryParse(parts[2], out var year) || year is < 2000 or > 2200)
            return null;
        if (!int.TryParse(parts[3], out var month) || month is < 1 or > 12)
            return null;

        return "/" + string.Join('/', parts);
    }

    internal static string? NormalizeLegacyUploadsPath(string value)
    {
        var parts = NormalizeUploadsParts(value);
        if (parts is null || parts.Length < 2 || !string.Equals(parts[0], "uploads", StringComparison.Ordinal))
            return null;
        return "/" + string.Join('/', parts);
    }

    private static string[]? NormalizeUploadsParts(string value)
    {
        var path = value.Split(['?', '#'], 2)[0].Trim();
        if (!path.StartsWith("/uploads/", StringComparison.Ordinal) || path.Contains('\\'))
            return null;

        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || parts.Any(static part => part is "." or ".." || string.IsNullOrWhiteSpace(part)))
            return null;
        return parts;
    }

    private static bool IsUnsafeStoredValue(string value) =>
        value.Any(static c => c < 0x20 || c == 0x7f)
        || value.Contains('\\')
        || value.StartsWith("//", StringComparison.Ordinal)
        || value.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith("blob:", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
        || IsInternalTenantPath(value)
        || IsFilesystemPath(value);

    private static bool IsFilesystemPath(string value) =>
        value.Length >= 3 && char.IsLetter(value[0]) && value[1] == ':' && (value[2] == '/' || value[2] == '\\')
        || value.StartsWith("/var/", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith("/home/", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith("/etc/", StringComparison.OrdinalIgnoreCase);

    private static bool IsInternalTenantPath(string value)
    {
        var path = value;
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri))
            path = uri.AbsolutePath;

        var pathOnly = path.Split(['?', '#'], 2)[0].Trim().ToLowerInvariant();
        return pathOnly == "/tenant-site" || pathOnly.StartsWith("/tenant-site/", StringComparison.Ordinal);
    }

    private static bool IsApiInternalHost(string host) =>
        host.Equals("api.merauke.go.id", StringComparison.OrdinalIgnoreCase)
        || host.StartsWith("api.", StringComparison.OrdinalIgnoreCase)
        || host.Contains("skpd-api", StringComparison.OrdinalIgnoreCase);

    private static string? DecodeSafely(string value)
    {
        try
        {
            var decoded = value;
            for (var i = 0; i < 2; i++)
            {
                var next = Uri.UnescapeDataString(decoded);
                if (string.Equals(next, decoded, StringComparison.Ordinal))
                    break;
                decoded = next;
            }
            return decoded;
        }
        catch
        {
            return null;
        }
    }
}
