using skpd_multi_tenant_api.Services;
using skpd_multi_tenant_api.Extensions;
using skpd_multi_tenant_api.Models;
using System.Security.Claims;
using Xunit;

namespace SecurityBaselineTests;

public sealed class Phase4C2BCustomCssValidationTests
{
    private readonly CustomCssValidationService _validator = new();

    [Fact]
    public void SafeCss_IsCompiledIntoTenantScopeDeterministically()
    {
        const string source = ".header, footer { color: #005bac; padding-top: 1rem; }";

        var first = _validator.ValidateAndCompile(source);
        var second = _validator.ValidateAndCompile(source);

        Assert.True(first.Valid);
        Assert.NotNull(first.CompiledCss);
        Assert.All(first.CompiledCss!.Split('{')[0].Split(','), selector =>
            Assert.StartsWith("[data-tenant-public-root] ", selector.Trim()));
        Assert.Equal(first.CompiledCss, second.CompiledCss);
        Assert.Equal(first.CssHash, second.CssHash);
        Assert.Equal(2, first.Summary.SelectorCount);
        Assert.Equal(2, first.Summary.DeclarationCount);
    }

    [Theory]
    [InlineData(".x { background-image: url(https://evil.test/x); }")]
    [InlineData(".x { color: red !important; }")]
    [InlineData("@import url('https://evil.test/x.css');")]
    [InlineData(".x { color: expression(alert(1)); }")]
    [InlineData(".x { color: var(--tenant-color); }")]
    [InlineData(".x { width: calc(100% - 1rem); }")]
    [InlineData("body { position: fixed; }")]
    [InlineData("[data-tenant-public-root] .x { color: red; }")]
    [InlineData(".admin .x { color: red; }")]
    [InlineData(".x { color: red; }</style><script>alert(1)</script>")]
    public void DangerousOrOutOfPolicyCss_IsRejected(string source)
    {
        var result = _validator.ValidateAndCompile(source);

        Assert.False(result.Valid);
        Assert.NotEmpty(result.Errors);
        Assert.Null(result.CompiledCss);
        Assert.Null(result.CssHash);
    }

    [Fact]
    public void MediaRule_StaysScopedAndWithinComplexitySummary()
    {
        const string source = "@media (max-width: 768px) { .header { font-size: 1rem; } }";

        var result = _validator.ValidateAndCompile(source);

        Assert.True(result.Valid);
        Assert.Contains("[data-tenant-public-root] .header", result.CompiledCss);
        Assert.Equal(2, result.Summary.RuleCount);
        Assert.Equal(2, result.Summary.MaxNestingDepth);
    }

    [Fact]
    public void SourceByteAndRuleLimits_AreEnforced()
    {
        var oversized = _validator.ValidateAndCompile(new string('a', 10_241));
        var tooManyRules = _validator.ValidateAndCompile(string.Concat(
            Enumerable.Range(0, 81).Select(index => $".x{index}{{color:red;}}")));

        Assert.Contains(oversized.Errors, error => error.Code == "custom_css_too_large");
        Assert.Contains(tooManyRules.Errors, error => error.Code == "custom_css_complexity_exceeded");
    }
}

[Collection(SecurityDatabaseCollection.Name)]
public sealed class Phase4C2BCustomCssDatabaseTests(SecurityDatabaseFixture fixture)
{
    [Fact]
    public async Task PublishNoChangeRollbackAndTenantIsolation_AreTransactional()
    {
        var templateId = 0;
        var tenantASettingId = 0;
        var tenantBSettingId = 0;
        try
        {
            await using (var connection = await fixture.Factory.CreateOpenConnectionAsync())
            {
                await using (var template = connection.CreateCommand())
                {
                    template.CommandText = """
                        INSERT INTO templates (name, code, is_active, created_at)
                        VALUES ('QA Custom CSS', @code, 1, UTC_TIMESTAMP());
                        SELECT LAST_INSERT_ID();
                        """;
                    template.Parameters.AddWithValue("@code", $"qa-css-{Guid.NewGuid():N}");
                    templateId = Convert.ToInt32(await template.ExecuteScalarAsync());
                }

                tenantASettingId = await InsertSettingAsync(connection, fixture.TenantAId, templateId);
                tenantBSettingId = await InsertSettingAsync(connection, fixture.TenantBId, templateId);
            }

            var validator = new CustomCssValidationService();
            var service = new CustomCssService(fixture.Factory);
            var firstValidation = validator.ValidateAndCompile(".header { color: #005bac; }");
            var secondValidation = validator.ValidateAndCompile(".header { color: #0066cc; }");
            var otherTenantValidation = validator.ValidateAndCompile(".footer { color: #111111; }");

            var first = await service.PublishAsync(fixture.TenantAId, fixture.UserId, firstValidation);
            var unchanged = await service.PublishAsync(fixture.TenantAId, fixture.UserId, firstValidation);
            var second = await service.PublishAsync(fixture.TenantAId, fixture.UserId, secondValidation);
            var otherTenant = await service.PublishAsync(fixture.TenantBId, fixture.UserId, otherTenantValidation);
            var crossTenantRollback = await service.RollbackAsync(
                fixture.TenantAId, fixture.UserId, otherTenant.RevisionId!.Value, validator);
            var rollback = await service.RollbackAsync(
                fixture.TenantAId, fixture.UserId, first.RevisionId!.Value, validator);

            Assert.Equal(1, first.Version);
            Assert.False(first.NoChange);
            Assert.True(unchanged.NoChange);
            Assert.Null(unchanged.RevisionId);
            Assert.Equal(1, unchanged.Version);
            Assert.Equal(2, second.Version);
            Assert.Null(crossTenantRollback);
            Assert.NotNull(rollback);
            Assert.Equal(3, rollback!.Version);
            Assert.Equal(first.RevisionId, rollback.RolledBackFromId);
            Assert.Equal(first.CssHash, rollback.CssHash);

            var themeService = new SkpdTemplatesService(fixture.Factory);
            await themeService.UpsertThemeAsync(fixture.TenantAId, new UpdateSkpdThemeRequest
            {
                TemplateId = templateId,
                PrimaryColor = "#005bac",
                HeaderStyle = "default",
                FooterStyle = "default",
                HeroLayout = "default"
            });

            var revisions = await service.GetRevisionsAsync(fixture.TenantAId);
            Assert.Equal([3, 2, 1], revisions.Select(item => item.Version).ToArray());

            var current = await service.GetCurrentAsync(fixture.TenantAId);
            Assert.NotNull(current);
            Assert.Equal(3, current!.Version);
            Assert.Equal(first.CssHash, current.CssHash);
            Assert.Equal(".header { color: #005bac; }", current.SourceCss);
        }
        finally
        {
            await CleanupAsync(templateId, tenantASettingId, tenantBSettingId);
        }
    }

    [Fact]
    public void CustomCssPermission_DoesNotGrantCrossTenantAccess()
    {
        var admin = Principal(fixture.TenantAId, "manage_custom_css");
        var templateOnly = Principal(fixture.TenantAId, "manage_skpd_templates");
        var superAdmin = Principal(null, "manage_all");

        Assert.True(admin.HasPermission("manage_custom_css"));
        Assert.True(admin.CanAccessSkpd(fixture.TenantAId));
        Assert.False(admin.CanAccessSkpd(fixture.TenantBId));
        Assert.False(templateOnly.HasPermission("manage_custom_css"));
        Assert.True(superAdmin.HasPermission("manage_custom_css"));
        Assert.True(superAdmin.CanAccessSkpd(fixture.TenantBId));
    }

    private static async Task<int> InsertSettingAsync(MySqlConnector.MySqlConnection connection, int skpdId, int templateId)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO skpd_templates (skpd_id, template_id, custom_css_version, created_at)
            VALUES (@skpdId, @templateId, 0, UTC_TIMESTAMP());
            SELECT LAST_INSERT_ID();
            """;
        command.Parameters.AddWithValue("@skpdId", skpdId);
        command.Parameters.AddWithValue("@templateId", templateId);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private async Task CleanupAsync(int templateId, params int[] settingIds)
    {
        if (templateId <= 0) return;
        await using var connection = await fixture.Factory.CreateOpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            DELETE FROM skpd_template_css_revisions
            WHERE skpd_template_id IN (@settingA, @settingB);
            DELETE FROM skpd_templates
            WHERE id IN (@settingA, @settingB);
            DELETE FROM templates WHERE id = @templateId;
            """;
        command.Parameters.AddWithValue("@settingA", settingIds.ElementAtOrDefault(0));
        command.Parameters.AddWithValue("@settingB", settingIds.ElementAtOrDefault(1));
        command.Parameters.AddWithValue("@templateId", templateId);
        await command.ExecuteNonQueryAsync();
    }

    private static ClaimsPrincipal Principal(int? skpdId, params string[] permissions)
    {
        var claims = permissions.Select(permission => new Claim("permission", permission)).ToList();
        if (skpdId.HasValue) claims.Add(new Claim("skpd_id", skpdId.Value.ToString()));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "custom-css-test"));
    }
}
