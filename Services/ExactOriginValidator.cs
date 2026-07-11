namespace skpd_multi_tenant_api.Services;

public static class ExactOriginValidator
{
    public static string ValidateConfiguredOrigin(string? value, bool isProduction)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            if (isProduction)
                throw new InvalidOperationException("BrowserSecurity:MainOrigin wajib diisi pada production.");

            return "http://localhost:3005";
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            || !string.IsNullOrEmpty(uri.UserInfo)
            || uri.AbsolutePath != "/"
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment)
            || (isProduction && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new InvalidOperationException("BrowserSecurity:MainOrigin harus berupa exact HTTP(S) origin tanpa path.");
        }

        return uri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
    }

    public static bool IsExactMatch(string? candidate, string configuredOrigin)
    {
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri))
            return false;

        return string.Equals(
            uri.GetLeftPart(UriPartial.Authority).TrimEnd('/'),
            configuredOrigin,
            StringComparison.OrdinalIgnoreCase)
            && uri.AbsolutePath == "/"
            && string.IsNullOrEmpty(uri.Query)
            && string.IsNullOrEmpty(uri.Fragment);
    }
}
