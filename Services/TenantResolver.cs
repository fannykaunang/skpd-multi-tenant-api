using Microsoft.Extensions.Options;
using skpd_multi_tenant_api.Options;

namespace skpd_multi_tenant_api.Services;

public interface ITenantResolver
{
    Task<int?> ResolveSkpdIdAsync(HttpContext httpContext, CancellationToken cancellationToken = default);
    Task<int?> ResolveSkpdIdByHostAsync(string host, CancellationToken cancellationToken = default);
}

public sealed class TenantResolver(
    IMySqlConnectionFactory connectionFactory,
    IOptions<TenantResolutionOptions> options,
    IHostEnvironment environment) : ITenantResolver
{
    public async Task<int?> ResolveSkpdIdAsync(HttpContext httpContext, CancellationToken cancellationToken = default)
    {
        // Forwarded headers are applied by trusted-proxy middleware before this service runs.
        // Never read X-Forwarded-Host directly here.
        return await ResolveSkpdIdByHostAsync(httpContext.Request.Host.Value ?? string.Empty, cancellationToken);
    }

    public async Task<int?> ResolveSkpdIdByHostAsync(
        string host,
        CancellationToken cancellationToken = default)
    {
        if (!HostNormalizer.TryNormalize(host, out var normalizedHost))
            return null;

        await using var connection = await connectionFactory.CreateOpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = @"
            SELECT id
            FROM skpd
            WHERE domain = @host
              AND is_active = 1
              AND deleted_at IS NULL
            LIMIT 1";
        command.Parameters.AddWithValue("@host", normalizedHost);

        var scalar = await command.ExecuteScalarAsync(cancellationToken);
        if (scalar is not null)
            return Convert.ToInt32(scalar);

        if (!environment.IsDevelopment() || !options.Value.AllowDevelopmentSlugFallback)
            return null;

        var slug = GetDevelopmentSlug(normalizedHost);
        if (string.IsNullOrWhiteSpace(slug))
            return null;

        await using var slugCommand = connection.CreateCommand();
        slugCommand.CommandText = @"
            SELECT id
            FROM skpd
            WHERE slug = @slug
              AND is_active = 1
              AND deleted_at IS NULL
            LIMIT 1";
        slugCommand.Parameters.AddWithValue("@slug", slug);

        var slugScalar = await slugCommand.ExecuteScalarAsync(cancellationToken);
        return slugScalar is null ? null : Convert.ToInt32(slugScalar);
    }

    private static string? GetDevelopmentSlug(string host)
    {
        if (host == "localhost")
            return null;

        if (host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
            return host[..^".localhost".Length].Split('.')[0];

        return host.Contains('.') ? null : host;
    }
}
