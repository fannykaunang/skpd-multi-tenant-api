using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using skpd_multi_tenant_api.Models;

namespace skpd_multi_tenant_api.Services;

public interface IAuthCookieService
{
    string AccessCookieName { get; }
    string RefreshCookieName { get; }
    string? GetAccessToken(HttpRequest request);
    string? GetRefreshToken(HttpRequest request);
    void SetTokenCookies(HttpResponse response, LoginResponse tokens);
    void ClearTokenCookies(HttpResponse response);
}

public sealed class AuthCookieService(IHostEnvironment environment) : IAuthCookieService
{
    private const string AccessPath = "/";
    private const string RefreshPath = "/api/v1/auth";
    private readonly bool _isProduction = environment.IsProduction();

    public string AccessCookieName => _isProduction ? "__Secure-skpd-access" : "skpd-access";
    public string RefreshCookieName => _isProduction ? "__Secure-skpd-refresh" : "skpd-refresh";

    public string? GetAccessToken(HttpRequest request) => request.Cookies[AccessCookieName];

    public string? GetRefreshToken(HttpRequest request) => request.Cookies[RefreshCookieName];

    public void SetTokenCookies(HttpResponse response, LoginResponse tokens)
    {
        response.Cookies.Append(AccessCookieName, tokens.AccessToken, CreateOptions(AccessPath, tokens.ExpiresAtUtc));
        response.Cookies.Append(
            RefreshCookieName,
            tokens.RefreshToken,
            CreateOptions(RefreshPath, tokens.RefreshTokenExpiresAtUtc));
    }

    public void ClearTokenCookies(HttpResponse response)
    {
        response.Cookies.Delete(AccessCookieName, CreateOptions(AccessPath, DateTimeOffset.UnixEpoch));
        response.Cookies.Delete(RefreshCookieName, CreateOptions(RefreshPath, DateTimeOffset.UnixEpoch));
    }

    private CookieOptions CreateOptions(string path, DateTimeOffset expires) => new()
    {
        HttpOnly = true,
        Secure = _isProduction,
        SameSite = SameSiteMode.Lax,
        Path = path,
        Expires = expires,
        IsEssential = true
    };
}
