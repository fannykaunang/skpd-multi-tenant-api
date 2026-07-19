namespace skpd_multi_tenant_api.Services;

public static class PublicSectionContract
{
    public static readonly IReadOnlySet<string> RendererKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "hero_slider",
        "news_grid",
        "gallery_grid",
        "contact_block",
        "service_grid",
        "agenda_list",
        "about_block",
        "default_section"
    };

    public static readonly IReadOnlySet<string> DataSourceKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "hero",
        "berita",
        "galeri",
        "kontak",
        "pages",
        "agenda",
        "layanan",
        "custom"
    };

    public static bool IsValidDefinition(string? rendererKey, string? dataSourceKey) =>
        !string.IsNullOrWhiteSpace(rendererKey)
        && !string.IsNullOrWhiteSpace(dataSourceKey)
        && RendererKeys.Contains(rendererKey.Trim())
        && DataSourceKeys.Contains(dataSourceKey.Trim());
}

public static class PublicLinkSafety
{
    private static readonly HashSet<string> AllowedExternalProtocols = new(StringComparer.OrdinalIgnoreCase)
    {
        Uri.UriSchemeHttp,
        Uri.UriSchemeHttps,
        "mailto",
        "tel"
    };

    public static string? NormalizeHref(string? value)
    {
        var raw = value?.Trim();
        if (string.IsNullOrWhiteSpace(raw))
            return "#";

        var decoded = DecodeSafely(raw);
        if (string.IsNullOrWhiteSpace(decoded)
            || HasUnsafeCharacters(decoded)
            || decoded.StartsWith("//", StringComparison.Ordinal)
            || IsInternalTenantPath(decoded))
        {
            return null;
        }

        if (decoded.StartsWith('#'))
            return decoded;

        if (Uri.TryCreate(decoded, UriKind.Absolute, out var absolute))
        {
            if (!AllowedExternalProtocols.Contains(absolute.Scheme)
                || IsInternalTenantPath(absolute.AbsolutePath))
            {
                return null;
            }

            return absolute.ToString();
        }

        var relative = decoded.StartsWith('/') ? decoded : $"/{decoded}";
        return IsInternalTenantPath(relative) ? null : relative;
    }

    public static string? NormalizeMediaUrl(string? value)
    {
        var raw = value?.Trim();
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var decoded = DecodeSafely(raw);
        if (string.IsNullOrWhiteSpace(decoded)
            || HasUnsafeCharacters(decoded)
            || decoded.StartsWith("//", StringComparison.Ordinal)
            || IsInternalTenantPath(decoded))
        {
            return null;
        }

        if (Uri.TryCreate(decoded, UriKind.Absolute, out var absolute))
        {
            if (!string.Equals(absolute.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(absolute.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                || IsInternalTenantPath(absolute.AbsolutePath))
            {
                return null;
            }

            return absolute.ToString();
        }

        var relative = decoded.StartsWith('/') ? decoded : $"/{decoded}";
        return IsInternalTenantPath(relative) ? null : relative;
    }

    private static bool HasUnsafeCharacters(string value) =>
        value.Any(static c => c < 0x20 || c == 0x7f || c == '\\');

    private static bool IsInternalTenantPath(string value)
    {
        var path = value;
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri))
            path = uri.AbsolutePath;

        var pathOnly = path.Split(['?', '#'], 2)[0].Trim().ToLowerInvariant();
        return pathOnly == "/tenant-site" || pathOnly.StartsWith("/tenant-site/", StringComparison.Ordinal);
    }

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
