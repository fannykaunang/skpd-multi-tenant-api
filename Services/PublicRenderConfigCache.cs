using System.Collections.Concurrent;
using Microsoft.Extensions.Caching.Memory;
using MySqlConnector;
using skpd_multi_tenant_api.Models;

namespace skpd_multi_tenant_api.Services;

public interface IPublicRenderConfigCache
{
    Task<PublicRenderConfigResponse?> GetOrCreateAsync(
        string host,
        Func<CancellationToken, Task<PublicRenderConfigResponse?>> factory,
        CancellationToken ct = default);

    void InvalidateHost(string host);
    void InvalidateSkpd(int skpdId);
    void InvalidateSkpds(IEnumerable<int> skpdIds);
    void InvalidateAll();
}

public interface IPublicRenderConfigInvalidator
{
    Task InvalidateSkpdAsync(int? skpdId, CancellationToken ct = default);
    Task InvalidateTemplateAsync(int templateId, CancellationToken ct = default);
    Task InvalidateSectionDefinitionAsync(string sectionCode, CancellationToken ct = default);
    Task InvalidateHeroSettingAsync(int heroSettingId, CancellationToken ct = default);
    Task InvalidateAllAsync(CancellationToken ct = default);
}

public sealed class PublicRenderConfigCache(IMemoryCache memoryCache, ILogger<PublicRenderConfigCache> logger)
    : IPublicRenderConfigCache
{
    private static readonly TimeSpan AbsoluteExpiration = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan SlidingExpiration = TimeSpan.FromMinutes(2);

    private readonly ConcurrentDictionary<string, int> _hostTenantIndex = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<int, ConcurrentDictionary<string, byte>> _tenantHostIndex = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _keyLocks = new(StringComparer.OrdinalIgnoreCase);

    public async Task<PublicRenderConfigResponse?> GetOrCreateAsync(
        string host,
        Func<CancellationToken, Task<PublicRenderConfigResponse?>> factory,
        CancellationToken ct = default)
    {
        var normalizedHost = NormalizeHost(host);
        if (string.IsNullOrWhiteSpace(normalizedHost))
            return await factory(ct);

        var cacheKey = BuildCacheKey(normalizedHost);
        if (memoryCache.TryGetValue<PublicRenderConfigResponse>(cacheKey, out var cached))
        {
            return cached;
        }

        var keyLock = _keyLocks.GetOrAdd(cacheKey, _ => new SemaphoreSlim(1, 1));
        await keyLock.WaitAsync(ct);
        try
        {
            if (memoryCache.TryGetValue<PublicRenderConfigResponse>(cacheKey, out cached))
            {
                return cached;
            }

            var config = await factory(ct);
            if (config is null)
                return null;

            memoryCache.Set(cacheKey, config, new MemoryCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = AbsoluteExpiration,
                SlidingExpiration = SlidingExpiration,
                Priority = CacheItemPriority.Normal
            });
            TrackTenantHost(config.Tenant.Id, normalizedHost);

            if (!string.IsNullOrWhiteSpace(config.Tenant.Slug))
                TrackTenantHost(config.Tenant.Id, config.Tenant.Slug);
            if (!string.IsNullOrWhiteSpace(config.Tenant.Domain))
                TrackTenantHost(config.Tenant.Id, config.Tenant.Domain);

            return config;
        }
        finally
        {
            keyLock.Release();
            _keyLocks.TryRemove(cacheKey, out _);
        }
    }

    public void InvalidateHost(string host)
    {
        var normalizedHost = NormalizeHost(host);
        if (string.IsNullOrWhiteSpace(normalizedHost))
            return;

        var cacheKey = BuildCacheKey(normalizedHost);
        memoryCache.Remove(cacheKey);

        if (_hostTenantIndex.TryRemove(normalizedHost, out var skpdId)
            && _tenantHostIndex.TryGetValue(skpdId, out var hostMap))
        {
            hostMap.TryRemove(normalizedHost, out _);
            if (hostMap.IsEmpty)
                _tenantHostIndex.TryRemove(skpdId, out _);
        }

        logger.LogDebug("Invalidated public render-config cache for host {Host}.", normalizedHost);
    }

    public void InvalidateSkpd(int skpdId)
    {
        if (skpdId <= 0)
            return;

        if (!_tenantHostIndex.TryRemove(skpdId, out var hostMap))
            return;

        foreach (var host in hostMap.Keys)
        {
            _hostTenantIndex.TryRemove(host, out _);
            memoryCache.Remove(BuildCacheKey(host));
        }

        logger.LogDebug("Invalidated public render-config cache for SKPD {SkpdId}.", skpdId);
    }

    public void InvalidateSkpds(IEnumerable<int> skpdIds)
    {
        foreach (var skpdId in skpdIds.Distinct())
        {
            InvalidateSkpd(skpdId);
        }
    }

    public void InvalidateAll()
    {
        foreach (var host in _hostTenantIndex.Keys)
        {
            memoryCache.Remove(BuildCacheKey(host));
        }

        _hostTenantIndex.Clear();
        _tenantHostIndex.Clear();
        logger.LogDebug("Invalidated all public render-config cache entries.");
    }

    private void TrackTenantHost(int skpdId, string host)
    {
        var normalizedHost = NormalizeHost(host);
        if (string.IsNullOrWhiteSpace(normalizedHost))
            return;

        _hostTenantIndex[normalizedHost] = skpdId;
        var hostMap = _tenantHostIndex.GetOrAdd(skpdId, _ => new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase));
        hostMap[normalizedHost] = 1;
    }

    private static string BuildCacheKey(string normalizedHost) => $"public-render-config:{normalizedHost}";

    private static string NormalizeHost(string host)
    {
        var value = host.Trim().ToLowerInvariant();
        if (value.Contains(',', StringComparison.Ordinal))
            value = value.Split(',', 2)[0].Trim();

        if (Uri.TryCreate(value, UriKind.Absolute, out var uri))
            value = uri.Host;

        var slashIndex = value.IndexOf('/', StringComparison.Ordinal);
        if (slashIndex >= 0)
            value = value[..slashIndex];

        var portIndex = value.LastIndexOf(':');
        if (portIndex > -1 && value.Count(c => c == ':') == 1)
            value = value[..portIndex];

        return value.Trim().Trim('.');
    }
}

public sealed class PublicRenderConfigInvalidator(
    IMySqlConnectionFactory connectionFactory,
    IPublicRenderConfigCache cache,
    ILogger<PublicRenderConfigInvalidator> logger)
    : IPublicRenderConfigInvalidator
{
    public Task InvalidateSkpdAsync(int? skpdId, CancellationToken ct = default)
    {
        if (skpdId.HasValue)
            cache.InvalidateSkpd(skpdId.Value);

        return Task.CompletedTask;
    }

    public async Task InvalidateTemplateAsync(int templateId, CancellationToken ct = default)
    {
        if (templateId <= 0)
            return;

        var skpdIds = await QueryIntListAsync(
            """
            SELECT DISTINCT skpd_id
            FROM skpd_templates
            WHERE template_id = @templateId
            """,
            cmd => cmd.Parameters.AddWithValue("@templateId", templateId),
            ct);

        cache.InvalidateSkpds(skpdIds);
    }

    public async Task InvalidateSectionDefinitionAsync(string sectionCode, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sectionCode))
            return;

        var skpdIds = await QueryIntListAsync(
            """
            SELECT DISTINCT skpd_id
            FROM (
                SELECT ss.skpd_id
                FROM skpd_sections ss
                WHERE ss.section_code = @sectionCode

                UNION

                SELECT st.skpd_id
                FROM template_sections ts
                INNER JOIN skpd_templates st ON st.template_id = ts.template_id
                WHERE ts.section_code = @sectionCode
            ) affected
            """,
            cmd => cmd.Parameters.AddWithValue("@sectionCode", sectionCode.Trim()),
            ct);

        cache.InvalidateSkpds(skpdIds);
    }

    public async Task InvalidateHeroSettingAsync(int heroSettingId, CancellationToken ct = default)
    {
        if (heroSettingId <= 0)
            return;

        var skpdIds = await QueryIntListAsync(
            """
            SELECT skpd_id
            FROM skpd_hero_settings
            WHERE id = @heroSettingId
            LIMIT 1
            """,
            cmd => cmd.Parameters.AddWithValue("@heroSettingId", heroSettingId),
            ct);

        cache.InvalidateSkpds(skpdIds);
    }

    public Task InvalidateAllAsync(CancellationToken ct = default)
    {
        cache.InvalidateAll();
        return Task.CompletedTask;
    }

    private async Task<IReadOnlyList<int>> QueryIntListAsync(
        string sql,
        Action<MySqlCommand> bind,
        CancellationToken ct)
    {
        try
        {
            var values = new List<int>();
            await using var connection = await connectionFactory.CreateOpenConnectionAsync(ct);
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = sql;
            bind(cmd);

            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                if (!reader.IsDBNull(0))
                    values.Add(reader.GetInt32(0));
            }

            return values;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Gagal menentukan tenant untuk invalidasi public render-config.");
            return [];
        }
    }
}
