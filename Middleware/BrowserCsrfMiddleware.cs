using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;
using skpd_multi_tenant_api.Options;
using skpd_multi_tenant_api.Services;

namespace skpd_multi_tenant_api.Middleware;

public sealed class BrowserCsrfMiddleware(RequestDelegate next)
{
    private static readonly HashSet<string> UnsafeMethods = new(StringComparer.OrdinalIgnoreCase)
    {
        HttpMethods.Post,
        HttpMethods.Put,
        HttpMethods.Patch,
        HttpMethods.Delete
    };

    public async Task InvokeAsync(
        HttpContext context,
        IAntiforgery antiforgery,
        IAuthCookieService authCookies,
        IOptions<BrowserSecurityOptions> options)
    {
        if (!context.Request.Path.StartsWithSegments("/api/v1")
            || !UnsafeMethods.Contains(context.Request.Method)
            || RequestTokenResolver.HasBearerToken(context.Request))
        {
            await next(context);
            return;
        }

        var hasAuthCookie = context.Request.Cookies.ContainsKey(authCookies.AccessCookieName)
                            || context.Request.Cookies.ContainsKey(authCookies.RefreshCookieName);
        var origin = context.Request.Headers.Origin.ToString();
        var isBrowserFlow = hasAuthCookie || origin.Length > 0;

        if (!isBrowserFlow)
        {
            await next(context);
            return;
        }

        if (!ExactOriginValidator.IsExactMatch(origin, options.Value.MainOrigin))
        {
            await RejectAsync(context, "origin_not_allowed", "Origin request tidak diizinkan.");
            return;
        }

        try
        {
            await antiforgery.ValidateRequestAsync(context);
        }
        catch (AntiforgeryValidationException)
        {
            await RejectAsync(context, "invalid_csrf_token", "Token CSRF tidak valid.");
            return;
        }

        await next(context);
    }

    private static Task RejectAsync(HttpContext context, string code, string message)
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        context.Response.ContentType = "application/json";
        context.Response.Headers.CacheControl = "no-store";
        return context.Response.WriteAsJsonAsync(new { code, message });
    }
}
