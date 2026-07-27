using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using skpd_multi_tenant_api.Options;
using MySqlConnector;
using skpd_multi_tenant_api.Services;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace SecurityBaselineTests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SecurityDatabaseCollection : ICollectionFixture<SecurityDatabaseFixture>
{
    public const string Name = "security-baseline-database";
}

public sealed class SecurityDatabaseFixture : IAsyncLifetime
{
    public IMySqlConnectionFactory Factory { get; private set; } = null!;
    public IMediaUrlPolicy MediaUrlPolicy { get; private set; } = null!;
    public int TenantAId { get; private set; }
    public int TenantBId { get; private set; }
    public long UserId { get; private set; }
    public string UserEmail { get; private set; } = string.Empty;
    public long DraftBeritaId { get; private set; }
    public long PublishedBeritaId { get; private set; }
    public int TenantBHeroId { get; private set; }
    public int TenantBSlideId { get; private set; }
    public string TenantADomain { get; private set; } = string.Empty;
    public string TenantASlug { get; private set; } = string.Empty;
    public string DraftSlug { get; private set; } = string.Empty;
    public string PublishedSlug { get; private set; } = string.Empty;
    public string RefreshToken { get; private set; } = string.Empty;
    public string RotationRefreshToken { get; private set; } = string.Empty;
    public string ConcurrentRefreshToken { get; private set; } = string.Empty;
    public string RevokedRefreshToken { get; private set; } = string.Empty;
    public string Phase1LogoutRefreshToken { get; private set; } = string.Empty;
    public string BeforeCutoffRefreshToken { get; private set; } = string.Empty;
    public string AfterCutoffRefreshToken { get; private set; } = string.Empty;

    public async Task InitializeAsync()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:MySql"] = FindConnectionString()
            })
            .Build();
        Factory = new MySqlConnectionFactory(configuration);
        MediaUrlPolicy = new MediaUrlPolicy(Options.Create(new MediaOptions
        {
            PublicOrigin = "https://media.merauke.go.id",
            StorageRoot = "wwwroot/uploads"
        }));

        var suffix = Guid.NewGuid().ToString("N")[..10];
        TenantASlug = $"qaseca{suffix}";
        var tenantBSlug = $"qasecb{suffix}";
        TenantADomain = $"{TenantASlug}.merauke.go.id";
        var tenantBDomain = $"{tenantBSlug}.merauke.go.id";
        DraftSlug = $"draft-{suffix}";
        PublishedSlug = $"published-{suffix}";
        RefreshToken = $"qa-logout-{Guid.NewGuid():N}";
        RotationRefreshToken = $"qa-rotation-{Guid.NewGuid():N}";
        ConcurrentRefreshToken = $"qa-concurrent-{Guid.NewGuid():N}";
        RevokedRefreshToken = $"qa-revoked-{Guid.NewGuid():N}";
        Phase1LogoutRefreshToken = $"qa-phase1-logout-{Guid.NewGuid():N}";
        BeforeCutoffRefreshToken = $"qa-before-cutoff-{Guid.NewGuid():N}";
        AfterCutoffRefreshToken = $"qa-after-cutoff-{Guid.NewGuid():N}";
        UserEmail = $"qa.security.{suffix}@local.test";

        await using var connection = await Factory.CreateOpenConnectionAsync();
        TenantAId = await InsertTenantAsync(connection, $"QSA{suffix[..6]}", TenantASlug, TenantADomain);
        TenantBId = await InsertTenantAsync(connection, $"QSB{suffix[..6]}", tenantBSlug, tenantBDomain);

        await using (var user = connection.CreateCommand())
        {
            user.CommandText = @"
                INSERT INTO users (skpd_id, username, email, password_hash, is_active)
                VALUES (@skpdId, @username, @email, 'not-used-by-tests', 1);
                SELECT LAST_INSERT_ID();";
            user.Parameters.AddWithValue("@skpdId", TenantAId);
            user.Parameters.AddWithValue("@username", $"qa_security_{suffix}");
            user.Parameters.AddWithValue("@email", UserEmail);
            UserId = Convert.ToInt64(await user.ExecuteScalarAsync());
        }

        DraftBeritaId = await InsertBeritaAsync(connection, TenantAId, UserId, DraftSlug, "draft");
        PublishedBeritaId = await InsertBeritaAsync(connection, TenantAId, UserId, PublishedSlug, "published");

        await using (var hero = connection.CreateCommand())
        {
            hero.CommandText = @"
                INSERT INTO skpd_hero_settings (skpd_id, hero_type, is_active)
                VALUES (@skpdId, 'slider', 1);
                SELECT LAST_INSERT_ID();";
            hero.Parameters.AddWithValue("@skpdId", TenantBId);
            TenantBHeroId = Convert.ToInt32(await hero.ExecuteScalarAsync());
        }

        await using (var slide = connection.CreateCommand())
        {
            slide.CommandText = @"
                INSERT INTO skpd_hero_slides (hero_setting_id, image_url, text_align, is_active)
                VALUES (@heroId, '/qa/security.jpg', 'middle-center', 1);
                SELECT LAST_INSERT_ID();";
            slide.Parameters.AddWithValue("@heroId", TenantBHeroId);
            TenantBSlideId = Convert.ToInt32(await slide.ExecuteScalarAsync());
        }

        await InsertRefreshTokenAsync(connection, RefreshToken, false);
        await InsertRefreshTokenAsync(connection, RotationRefreshToken, false);
        await InsertRefreshTokenAsync(connection, ConcurrentRefreshToken, false);
        await InsertRefreshTokenAsync(connection, RevokedRefreshToken, true);
        await InsertRefreshTokenAsync(connection, Phase1LogoutRefreshToken, false);
        await InsertRefreshTokenAsync(connection, BeforeCutoffRefreshToken, false, expiryDays: 30, storePlaintext: true);
        await InsertRefreshTokenAsync(connection, AfterCutoffRefreshToken, false, expiryDays: 30, storePlaintext: true);
    }

    public async Task DisposeAsync()
    {
        if (Factory is null)
            return;

        await using var connection = await Factory.CreateOpenConnectionAsync();
        var commands = new[]
        {
            "DELETE FROM audit_logs WHERE user_id = @userId",
            "DELETE FROM otp_codes WHERE email = @userEmail",
            "DELETE FROM refresh_tokens WHERE user_id = @userId",
            "DELETE FROM berita WHERE skpd_id IN (@tenantA, @tenantB)",
            "DELETE FROM skpd_hero_settings WHERE skpd_id IN (@tenantA, @tenantB)",
            "DELETE FROM users WHERE id = @userId",
            "DELETE FROM skpd WHERE id IN (@tenantA, @tenantB)"
        };

        foreach (var sql in commands)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.Parameters.AddWithValue("@userId", UserId);
            command.Parameters.AddWithValue("@userEmail", UserEmail);
            command.Parameters.AddWithValue("@tenantA", TenantAId);
            command.Parameters.AddWithValue("@tenantB", TenantBId);
            await command.ExecuteNonQueryAsync();
        }
    }

    private static async Task<int> InsertTenantAsync(
        MySqlConnection connection,
        string code,
        string slug,
        string domain)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = @"
            INSERT INTO skpd (kode, nama, slug, domain, is_active)
            VALUES (@code, @name, @slug, @domain, 1);
            SELECT LAST_INSERT_ID();";
        command.Parameters.AddWithValue("@code", code);
        command.Parameters.AddWithValue("@name", $"QA Security {slug}");
        command.Parameters.AddWithValue("@slug", slug);
        command.Parameters.AddWithValue("@domain", domain);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private static async Task<long> InsertBeritaAsync(
        MySqlConnection connection,
        int skpdId,
        long userId,
        string slug,
        string status)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = @"
            INSERT INTO berita (skpd_id, title, slug, content, status, published_at, created_by)
            VALUES (@skpdId, @title, @slug, '<p>QA</p>', @status,
                    CASE WHEN @status = 'published' THEN UTC_TIMESTAMP() ELSE NULL END, @userId);
            SELECT LAST_INSERT_ID();";
        command.Parameters.AddWithValue("@skpdId", skpdId);
        command.Parameters.AddWithValue("@title", $"QA {status} {slug}");
        command.Parameters.AddWithValue("@slug", slug);
        command.Parameters.AddWithValue("@status", status);
        command.Parameters.AddWithValue("@userId", userId);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static string FindConnectionString()
    {
        var fromEnvironment = Environment.GetEnvironmentVariable("ConnectionStrings__MySql");
        if (!string.IsNullOrWhiteSpace(fromEnvironment))
            return fromEnvironment;

        for (var directory = new DirectoryInfo(Directory.GetCurrentDirectory());
             directory is not null;
             directory = directory.Parent)
        {
            var candidates = new[]
            {
                Path.Combine(directory.FullName, "skpd-multi-tenant-api", ".env.local"),
                Path.Combine(directory.FullName, ".env.local")
            };

            foreach (var candidate in candidates)
            {
                if (!File.Exists(candidate))
                    continue;

                var line = File.ReadLines(candidate)
                    .FirstOrDefault(value => value.StartsWith("ConnectionStrings__MySql=", StringComparison.Ordinal));
                if (line is not null)
                    return line[(line.IndexOf('=') + 1)..];
            }
        }

        throw new InvalidOperationException("ConnectionStrings__MySql tidak ditemukan untuk integration test.");
    }

    private async Task InsertRefreshTokenAsync(
        MySqlConnection connection,
        string tokenValue,
        bool revoked,
        int expiryDays = 1,
        bool storePlaintext = false)
    {
        await using var token = connection.CreateCommand();
        token.CommandText = @"
            INSERT INTO refresh_tokens (user_id, token, expires_at, revoked)
            VALUES (@userId, @token, UTC_TIMESTAMP() + INTERVAL @expiryDays DAY, @revoked)";
        token.Parameters.AddWithValue("@userId", UserId);
        token.Parameters.AddWithValue("@token", storePlaintext ? tokenValue : HashToken(tokenValue));
        token.Parameters.AddWithValue("@revoked", revoked ? 1 : 0);
        token.Parameters.AddWithValue("@expiryDays", expiryDays);
        await token.ExecuteNonQueryAsync();
    }

    public static string HashToken(string token) =>
        $"sha256:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant()}";
}
