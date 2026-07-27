using System.Security.Claims;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using MySqlConnector;
using skpd_multi_tenant_api.Extensions;
using skpd_multi_tenant_api.Options;
using skpd_multi_tenant_api.Services;
using Xunit;

namespace SecurityBaselineTests;

[Collection(SecurityDatabaseCollection.Name)]
public sealed class SecurityBaselineTests(SecurityDatabaseFixture fixture)
{
    [Fact]
    public void HostNormalizer_NormalizesCasePortAndTrailingDot()
    {
        var valid = HostNormalizer.TryNormalize("DISKOMINFO.MERAUKE.GO.ID.:443", out var host);

        Assert.True(valid);
        Assert.Equal("diskominfo.merauke.go.id", host);
    }

    [Fact]
    public async Task TenantResolver_RequiresExactProductionDomainAndRejectsSpoofing()
    {
        var resolver = CreateResolver(Environments.Production, allowDevelopmentSlugFallback: true);

        Assert.Equal(
            fixture.TenantAId,
            await resolver.ResolveSkpdIdByHostAsync($"{fixture.TenantADomain.ToUpperInvariant()}.:443"));
        Assert.Null(await resolver.ResolveSkpdIdByHostAsync(fixture.TenantASlug));
        Assert.Null(await resolver.ResolveSkpdIdByHostAsync($"{fixture.TenantADomain}.evil.test"));
    }

    [Fact]
    public async Task TenantResolver_AllowsExplicitDevelopmentSlugFallbackOnlyInDevelopment()
    {
        var disabled = CreateResolver(Environments.Development, allowDevelopmentSlugFallback: false);
        var enabled = CreateResolver(Environments.Development, allowDevelopmentSlugFallback: true);

        Assert.Null(await disabled.ResolveSkpdIdByHostAsync(fixture.TenantASlug));
        Assert.Equal(fixture.TenantAId, await enabled.ResolveSkpdIdByHostAsync(fixture.TenantASlug));
    }

    [Fact]
    public async Task PublicBeritaService_ReturnsPublishedTenantDataOnly()
    {
        var service = new BeritaService(fixture.Factory, fixture.MediaUrlPolicy);

        var items = await service.GetPublishedAsync(fixture.TenantAId, null, 1, 20);
        var draft = await service.GetPublishedBySlugAsync(fixture.DraftSlug, fixture.TenantAId);
        var published = await service.GetPublishedBySlugAsync(fixture.PublishedSlug, fixture.TenantAId);
        var crossTenant = await service.GetPublishedBySlugAsync(fixture.PublishedSlug, fixture.TenantBId);

        Assert.DoesNotContain(items, item => item.Id == fixture.DraftBeritaId);
        Assert.Contains(items, item => item.Id == fixture.PublishedBeritaId);
        Assert.Null(draft);
        Assert.NotNull(published);
        Assert.Null(crossTenant);
    }

    [Fact]
    public async Task AdminCannotBypassTenantButSuperAdminCan()
    {
        var heroService = new SkpdHeroSettingsService(fixture.Factory, fixture.MediaUrlPolicy);
        var objectSkpdId = await heroService.GetSlideSkpdIdAsync(fixture.TenantBSlideId);
        Assert.Equal(fixture.TenantBId, objectSkpdId);

        var admin = CreatePrincipal(fixture.TenantAId, "Admin", "manage_skpd_hero_settings");
        var superAdmin = CreatePrincipal(null, "SuperAdmin", "manage_all");

        Assert.False(admin.CanAccessSkpd(objectSkpdId!.Value));
        Assert.True(superAdmin.CanAccessSkpd(objectSkpdId.Value));
    }

    [Fact]
    public async Task LogoutRevokesRefreshTokenAndPreventsReuse()
    {
        var auth = new AuthService(
            fixture.Factory,
            Options.Create(new JwtOptions
            {
                Issuer = "security-tests",
                Audience = "security-tests",
                SecretKey = "security-tests-secret-key-at-least-32-bytes",
                ExpiryMinutes = 15,
                RefreshTokenExpiryDays = 7
            }),
            Options.Create(new RefreshTokenCompatibilityOptions()),
            TimeProvider.System,
            new NoopOtpService(),
            new NoopEmailService());

        Assert.True(await auth.LogoutAsync(fixture.RefreshToken, "127.0.0.1", "security-test"));
        Assert.Null(await auth.RefreshTokenAsync(fixture.RefreshToken));

        await using var connection = await fixture.Factory.CreateOpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = @"
            SELECT rt.revoked,
                   EXISTS(
                       SELECT 1 FROM audit_logs al
                       WHERE al.user_id = @userId
                         AND al.event_type = 'auth.logout'
                         AND al.reason = 'refresh_token_revoked'
                   ) AS audited
            FROM refresh_tokens rt
            WHERE rt.token = @token";
        command.Parameters.AddWithValue("@userId", fixture.UserId);
        command.Parameters.AddWithValue("@token", SecurityDatabaseFixture.HashToken(fixture.RefreshToken));
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.True(reader.GetBoolean("revoked"));
        Assert.True(reader.GetBoolean("audited"));
    }

    [Fact]
    public void CorsAllowlist_RejectsTenantAndWildcardOrigins()
    {
        var allowed = CorsOriginValidator.Validate(["https://merauke.go.id"], isProduction: true);

        Assert.True(CorsOriginValidator.IsAllowed("https://merauke.go.id", allowed));
        Assert.False(CorsOriginValidator.IsAllowed("https://dinkes.merauke.go.id", allowed));
        Assert.Throws<InvalidOperationException>(() =>
            CorsOriginValidator.Validate(["https://*.merauke.go.id"], isProduction: true));
    }

    private TenantResolver CreateResolver(string environmentName, bool allowDevelopmentSlugFallback) =>
        new(
            fixture.Factory,
            Options.Create(new TenantResolutionOptions
            {
                AllowDevelopmentSlugFallback = allowDevelopmentSlugFallback
            }),
            new TestHostEnvironment(environmentName));

    private static ClaimsPrincipal CreatePrincipal(int? skpdId, string role, params string[] permissions)
    {
        var claims = new List<Claim> { new(ClaimTypes.Role, role) };
        if (skpdId.HasValue)
            claims.Add(new Claim("skpd_id", skpdId.Value.ToString()));
        claims.AddRange(permissions.Select(permission => new Claim("permission", permission)));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "security-test"));
    }

    private sealed class TestHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "SecurityBaselineTests";
        public string ContentRootPath { get; set; } = Directory.GetCurrentDirectory();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class NoopOtpService : IOtpService
    {
        public Task<string> GenerateAndStoreAsync(
            MySqlConnection connection,
            string email,
            string type = "login",
            CancellationToken ct = default) => throw new NotSupportedException();

        public Task<bool> VerifyAsync(
            MySqlConnection connection,
            string email,
            string code,
            string type = "login",
            CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class NoopEmailService : IEmailService
    {
        public Task SendOtpAsync(string toEmail, string otpCode, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }
}
