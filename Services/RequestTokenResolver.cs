using Microsoft.Net.Http.Headers;

namespace skpd_multi_tenant_api.Services;

public static class RequestTokenResolver
{
    public static string? Resolve(HttpRequest request, string accessCookieName)
    {
        var authorization = request.Headers.Authorization.ToString();
        if (authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            var token = authorization["Bearer ".Length..].Trim();
            return token.Length > 0 ? token : null;
        }

        return request.Cookies[accessCookieName];
    }

    public static bool HasBearerToken(HttpRequest request)
    {
        var authorization = request.Headers[HeaderNames.Authorization].ToString();
        return authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
               && authorization["Bearer ".Length..].Trim().Length > 0;
    }
}
