using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MySqlConnector;
using skpd_multi_tenant_api.Middleware;
using skpd_multi_tenant_api.Models;
using skpd_multi_tenant_api.Options;
using skpd_multi_tenant_api.Services;
using Xunit;

namespace SecurityBaselineTests;

[Collection(SecurityDatabaseCollection.Name)]
public sealed class Phase1SecurityTests(SecurityDatabaseFixture fixture)
{
    [Fact]
    public void ProductionCookies_AreSecureHostOnlyAndUseExpectedPaths()
    {
        var cookies = new AuthCookieService(new TestHostEnvironment(Environments.Production));
        var context = new DefaultHttpContext();
        cookies.SetTokenCookies(context.Response, CreateLoginResponse());

        var setCookies = context.Response.Headers.SetCookie.ToArray();
        Assert.Contains(setCookies, value => HasCookieContract(value!, "__Secure-skpd-access", "/"));
        Assert.Contains(setCookies, value => HasCookieContract(value!, "__Secure-skpd-refresh", "/api/v1/auth"));
        Assert.All(setCookies, value => Assert.DoesNotContain("domain=", value, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void BrowserLoginResponse_DoesNotSerializeTokens()
    {
        var response = new BrowserLoginResponse(
            "success",
            "Login berhasil",
            new BrowserSessionData("qa-user", 10, DateTime.UtcNow.AddMinutes(15)));

        var json = JsonSerializer.Serialize(response, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.DoesNotContain("accessToken", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("refreshToken", json, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("username", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void LogoutCookieDeletion_UsesTheSameProductionNamesPathsAndSecurityAttributes()
    {
        var cookies = new AuthCookieService(new TestHostEnvironment(Environments.Production));
        var context = new DefaultHttpContext();
        cookies.ClearTokenCookies(context.Response);

        var setCookies = context.Response.Headers.SetCookie.ToArray();
        Assert.Contains(setCookies, value => HasCookieContract(value!, "__Secure-skpd-access", "/"));
        Assert.Contains(setCookies, value => HasCookieContract(value!, "__Secure-skpd-refresh", "/api/v1/auth"));
        Assert.All(setCookies, value => Assert.Contains("expires=", value, StringComparison.OrdinalIgnoreCase));
        Assert.All(setCookies, value => Assert.DoesNotContain("domain=", value, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void JwtTokenResolver_PrioritizesBearerThenCookieAndIgnoresQuery()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers.Cookie = "skpd-access=cookie-token";
        context.Request.Headers.Authorization = "Bearer header-token";
        context.Request.QueryString = new QueryString("?access_token=query-token");

        Assert.Equal("header-token", RequestTokenResolver.Resolve(context.Request, "skpd-access"));

        context.Request.Headers.Remove("Authorization");
        Assert.Equal("cookie-token", RequestTokenResolver.Resolve(context.Request, "skpd-access"));

        context.Request.Headers.Remove("Cookie");
        Assert.Null(RequestTokenResolver.Resolve(context.Request, "skpd-access"));
    }

    [Fact]
    public async Task Csrf_RejectsMissingWrongAndDisallowedOrigin_ButAcceptsValidAndBearer()
    {
        await using var app = await CreateCsrfAppAsync();
        using var client = app.GetTestClient();
        using var csrfResponse = await client.GetAsync("/api/v1/auth/csrf");
        var csrfBody = await csrfResponse.Content.ReadFromJsonAsync<CsrfResponse>();
        var antiforgeryCookie = csrfResponse.Headers.GetValues("Set-Cookie").Single().Split(';', 2)[0];

        using var missing = CreateMutation(antiforgeryCookie, "https://merauke.go.id");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(missing)).StatusCode);

        using var wrong = CreateMutation(antiforgeryCookie, "https://merauke.go.id", "wrong-token");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(wrong)).StatusCode);

        using var disallowed = CreateMutation(antiforgeryCookie, "https://tenant.merauke.go.id", csrfBody!.Token);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(disallowed)).StatusCode);

        using var valid = CreateMutation(antiforgeryCookie, "https://merauke.go.id", csrfBody.Token);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(valid)).StatusCode);

        using var bearer = new HttpRequestMessage(HttpMethod.Post, "/api/v1/admin-mutation");
        bearer.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "api-client-token");
        bearer.Headers.Add("Origin", "https://tenant.merauke.go.id");
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(bearer)).StatusCode);
    }

    [Fact]
    public async Task AuthResponses_AreNoStoreForSuccessAndUnauthorized()
    {
        await using var app = await CreateAuthNoStoreAppAsync();
        using var client = app.GetTestClient();

        using var anonymous = await client.GetAsync("/api/v1/auth/me");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Contains("no-store", anonymous.Headers.CacheControl!.ToString());

        using var authenticatedRequest = new HttpRequestMessage(HttpMethod.Get, "/api/v1/auth/me");
        authenticatedRequest.Headers.Add("X-Test-Session", "valid");
        using var authenticated = await client.SendAsync(authenticatedRequest);
        Assert.Equal(HttpStatusCode.OK, authenticated.StatusCode);
        Assert.Contains("no-store", authenticated.Headers.CacheControl!.ToString());
    }

    [Fact]
    public async Task CsrfTokens_FromTwoTabsRemainValidWithTheSharedCookie()
    {
        await using var app = await CreateCsrfAppAsync();
        using var client = app.GetTestClient();

        using var tabAResponse = await client.GetAsync("/api/v1/auth/csrf");
        var tabAToken = (await tabAResponse.Content.ReadFromJsonAsync<CsrfResponse>())!.Token;
        var sharedCookie = tabAResponse.Headers.GetValues("Set-Cookie").Single().Split(';', 2)[0];

        using var tabBRequest = new HttpRequestMessage(HttpMethod.Get, "/api/v1/auth/csrf");
        tabBRequest.Headers.Add("Cookie", sharedCookie);
        using var tabBResponse = await client.SendAsync(tabBRequest);
        var tabBToken = (await tabBResponse.Content.ReadFromJsonAsync<CsrfResponse>())!.Token;

        using var tabAMutation = CreateMutation(sharedCookie, "https://merauke.go.id", tabAToken);
        using var tabBMutation = CreateMutation(sharedCookie, "https://merauke.go.id", tabBToken);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(tabAMutation)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(tabBMutation)).StatusCode);
    }

    [Fact]
    public async Task RefreshRotation_IsAtomicHashedAndRejectsReplayAndRevokedTokens()
    {
        var auth = CreateAuthService();
        var rotated = await auth.RefreshTokenAsync(fixture.RotationRefreshToken);
        Assert.NotNull(rotated);
        Assert.Null(await auth.RefreshTokenAsync(fixture.RotationRefreshToken));
        Assert.Null(await auth.RefreshTokenAsync(fixture.RevokedRefreshToken));

        var expectedHash = HashToken(rotated!.RefreshToken);
        await using var connection = await fixture.Factory.CreateOpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM refresh_tokens WHERE user_id = @userId AND token = @token AND revoked = 0";
        command.Parameters.AddWithValue("@userId", fixture.UserId);
        command.Parameters.AddWithValue("@token", expectedHash);
        Assert.Equal(1, Convert.ToInt32(await command.ExecuteScalarAsync()));

        var concurrent = await Task.WhenAll(
            auth.RefreshTokenAsync(fixture.ConcurrentRefreshToken),
            auth.RefreshTokenAsync(fixture.ConcurrentRefreshToken));
        Assert.Equal(1, concurrent.Count(result => result is not null));
    }

    [Fact]
    public async Task LogoutService_IsIdempotentAtEndpointContractLevelAndRejectsReuse()
    {
        var auth = CreateAuthService();
        Assert.True(await auth.LogoutAsync(fixture.Phase1LogoutRefreshToken, "127.0.0.1", "phase1-test"));
        Assert.False(await auth.LogoutAsync(fixture.Phase1LogoutRefreshToken, "127.0.0.1", "phase1-test"));
        Assert.Null(await auth.RefreshTokenAsync(fixture.Phase1LogoutRefreshToken));
    }

    [Fact]
    public async Task LegacyPlaintextRefreshToken_IsAcceptedBeforeAndRejectedAfterCutoff()
    {
        var beforeCutoff = new MutableTimeProvider(new DateTimeOffset(2026, 7, 18, 12, 0, 0, TimeSpan.Zero));
        var afterCutoff = new MutableTimeProvider(new DateTimeOffset(2026, 7, 19, 0, 0, 0, TimeSpan.Zero));

        Assert.NotNull(await CreateAuthService(beforeCutoff).RefreshTokenAsync(fixture.BeforeCutoffRefreshToken));
        Assert.Null(await CreateAuthService(afterCutoff).RefreshTokenAsync(fixture.AfterCutoffRefreshToken));
    }

    [Fact]
    public async Task Otp_IsHashedExpiresHasMaxAttemptsAndCanOnlyBeUsedOnce()
    {
        var time = new MutableTimeProvider(new DateTimeOffset(2026, 7, 11, 9, 0, 0, TimeSpan.Zero));
        var otp = new OtpService(
            Options.Create(new OtpOptions
            {
                ExpiryMinutes = 5,
                MaxAttempts = 5,
                HashKey = "phase1-tests-otp-hash-key-at-least-32-bytes"
            }),
            time);

        await using var connection = await fixture.Factory.CreateOpenConnectionAsync();
        var oneTimeCode = await otp.GenerateAndStoreAsync(connection, fixture.UserEmail, "login");
        await using (var stored = connection.CreateCommand())
        {
            stored.CommandText = @"
                SELECT code FROM otp_codes
                WHERE email = @email AND type = 'login' AND is_used = 0
                ORDER BY id DESC LIMIT 1";
            stored.Parameters.AddWithValue("@email", fixture.UserEmail);
            var storedValue = Convert.ToString(await stored.ExecuteScalarAsync());
            Assert.NotEqual(oneTimeCode, storedValue);
            Assert.StartsWith("hmac-sha256:", storedValue);
        }

        Assert.True(await otp.VerifyAsync(connection, fixture.UserEmail, oneTimeCode, "login"));
        Assert.False(await otp.VerifyAsync(connection, fixture.UserEmail, oneTimeCode, "login"));

        var limitedCode = await otp.GenerateAndStoreAsync(connection, fixture.UserEmail, "login");
        var wrongCode = limitedCode == "000000" ? "999999" : "000000";
        for (var attempt = 0; attempt < 5; attempt++)
            Assert.False(await otp.VerifyAsync(connection, fixture.UserEmail, wrongCode, "login"));
        Assert.False(await otp.VerifyAsync(connection, fixture.UserEmail, limitedCode, "login"));

        var expiredCode = await otp.GenerateAndStoreAsync(connection, fixture.UserEmail, "login");
        time.Advance(TimeSpan.FromMinutes(6));
        Assert.False(await otp.VerifyAsync(connection, fixture.UserEmail, expiredCode, "login"));
    }

    [Fact]
    public async Task EmailService_DisableSendSkipsSmtpDeliveryForQa()
    {
        var email = new EmailService(
            Options.Create(new SmtpOptions
            {
                DisableSend = true,
                Host = "smtp.invalid.local",
                Port = 25,
                From = "noreply@example.test",
            }),
            NullLogger<EmailService>.Instance);

        await email.SendOtpAsync("qa@example.test", "123456");
    }

    private AuthService CreateAuthService(TimeProvider? timeProvider = null) => new(
        fixture.Factory,
        Options.Create(new JwtOptions
        {
            Issuer = "phase1-tests",
            Audience = "phase1-tests",
            SecretKey = "phase1-tests-secret-key-at-least-32-bytes",
            ExpiryMinutes = 15,
            RefreshTokenExpiryDays = 7
        }),
        Options.Create(new RefreshTokenCompatibilityOptions()),
        timeProvider ?? TimeProvider.System,
        new NoopOtpService(),
        new NoopEmailService());

    private static async Task<WebApplication> CreateCsrfAppAsync()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Development
        });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<IAuthCookieService, AuthCookieService>();
        builder.Services.Configure<BrowserSecurityOptions>(options => options.MainOrigin = "https://merauke.go.id");
        builder.Services.AddAntiforgery(options =>
        {
            options.HeaderName = "X-CSRF-TOKEN";
            options.Cookie.Name = "skpd-csrf-test";
            options.Cookie.Path = "/";
        });

        var app = builder.Build();
        app.UseMiddleware<BrowserCsrfMiddleware>();
        app.Run(async context =>
        {
            if (HttpMethods.IsGet(context.Request.Method)
                && context.Request.Path == "/api/v1/auth/csrf")
            {
                var antiforgery = context.RequestServices.GetRequiredService<IAntiforgery>();
                var tokens = antiforgery.GetAndStoreTokens(context);
                await context.Response.WriteAsJsonAsync(new CsrfResponse(tokens.RequestToken!));
                return;
            }

            await context.Response.WriteAsJsonAsync(new { status = "ok" });
        });
        await app.StartAsync();
        return app;
    }

    private static async Task<WebApplication> CreateAuthNoStoreAppAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        var app = builder.Build();
        app.UseMiddleware<AuthResponseSecurityMiddleware>();
        app.Run(async context =>
        {
            if (context.Request.Headers["X-Test-Session"] != "valid")
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }
            await context.Response.WriteAsJsonAsync(new CurrentUserResponse(
                "1", "qa", 1, ["Admin"], ["view_berita"], false));
        });
        await app.StartAsync();
        return app;
    }

    private static HttpRequestMessage CreateMutation(string cookie, string origin, string? csrfToken = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/admin-mutation");
        request.Headers.Add("Cookie", cookie);
        request.Headers.Add("Origin", origin);
        if (csrfToken is not null) request.Headers.Add("X-CSRF-TOKEN", csrfToken);
        return request;
    }

    private static bool HasCookieContract(string value, string name, string path) =>
        value.StartsWith($"{name}=", StringComparison.Ordinal)
        && value.Contains("httponly", StringComparison.OrdinalIgnoreCase)
        && value.Contains("secure", StringComparison.OrdinalIgnoreCase)
        && value.Contains("samesite=lax", StringComparison.OrdinalIgnoreCase)
        && value.Contains($"path={path}", StringComparison.OrdinalIgnoreCase);

    private static LoginResponse CreateLoginResponse() => new()
    {
        AccessToken = "access-value",
        RefreshToken = "refresh-value",
        ExpiresAtUtc = DateTime.UtcNow.AddMinutes(15),
        RefreshTokenExpiresAtUtc = DateTime.UtcNow.AddDays(7),
        Username = "qa-user",
        SkpdId = 1
    };

    private static string HashToken(string token) =>
        $"sha256:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant()}";

    private sealed record CsrfResponse(string Token);

    private sealed class TestHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "Phase1SecurityTests";
        public string ContentRootPath { get; set; } = Directory.GetCurrentDirectory();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class NoopOtpService : IOtpService
    {
        public Task<string> GenerateAndStoreAsync(MySqlConnection connection, string email, string type = "login", CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<bool> VerifyAsync(MySqlConnection connection, string email, string code, string type = "login", CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class NoopEmailService : IEmailService
    {
        public Task SendOtpAsync(string toEmail, string otpCode, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class MutableTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private DateTimeOffset _utcNow = utcNow;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan duration) => _utcNow = _utcNow.Add(duration);
    }
}
