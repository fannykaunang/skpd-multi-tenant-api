namespace skpd_multi_tenant_api.Services;

public static class CorsOriginValidator
{
    public static bool IsAllowed(string origin, IReadOnlyCollection<string> allowedOrigins) =>
        allowedOrigins.Contains(origin.Trim().TrimEnd('/'), StringComparer.OrdinalIgnoreCase);

    public static string[] Validate(IEnumerable<string> origins, bool isProduction)
    {
        var normalized = origins
            .Where(origin => !string.IsNullOrWhiteSpace(origin))
            .Select(origin => origin.Trim().TrimEnd('/'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        foreach (var origin in normalized)
        {
            if (origin.Contains('*')
                || !Uri.TryCreate(origin, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
                || uri.AbsolutePath != "/"
                || !string.IsNullOrEmpty(uri.Query)
                || !string.IsNullOrEmpty(uri.Fragment))
            {
                throw new InvalidOperationException($"Origin CORS tidak valid: '{origin}'. Gunakan origin exact tanpa wildcard/path.");
            }

            if (isProduction && uri.Scheme != Uri.UriSchemeHttps)
                throw new InvalidOperationException($"Origin CORS production wajib HTTPS: '{origin}'.");
        }

        if (isProduction && normalized.Length == 0)
            throw new InvalidOperationException("Cors:AllowedOrigins wajib diisi pada production.");

        return normalized;
    }
}
