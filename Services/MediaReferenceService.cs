using MySqlConnector;
using skpd_multi_tenant_api.Models;

namespace skpd_multi_tenant_api.Services;

public interface IMediaReferenceService
{
    Task<IReadOnlyList<MediaReference>> FindReferencesAsync(MediaItem media, CancellationToken ct = default);
}

public sealed class MediaReferenceService(
    IMySqlConnectionFactory connectionFactory,
    IMediaUrlPolicy mediaUrlPolicy)
    : IMediaReferenceService
{
    private const int MaxReferences = 25;

    public async Task<IReadOnlyList<MediaReference>> FindReferencesAsync(MediaItem media, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(media.FilePath))
            return [];

        var storagePath = mediaUrlPolicy.Classify(media.FilePath).StoragePath;
        if (storagePath is null)
            return [new MediaReference { EntityType = "media", EntityId = media.Id, Field = "file_path_invalid" }];

        var publicUrl = mediaUrlPolicy.ResolvePublicMediaUrl(storagePath) ?? storagePath;
        var values = new[] { storagePath, publicUrl }.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        var refs = new List<MediaReference>();
        await using var connection = await connectionFactory.CreateOpenConnectionAsync(ct);

        await AddColumnMatchesAsync(connection, refs, "skpd", "logo_url", "skpd_id", media.SkpdId, values, hasDeletedAt: true, ct);
        await AddColumnMatchesAsync(connection, refs, "berita", "thumbnail_url", "skpd_id", media.SkpdId, values, hasDeletedAt: true, ct);
        await AddColumnMatchesAsync(connection, refs, "skpd_hero_settings", "background_image", "skpd_id", media.SkpdId, values, hasDeletedAt: false, ct);
        await AddColumnMatchesAsync(connection, refs, "skpd_hero_settings", "video_url", "skpd_id", media.SkpdId, values, hasDeletedAt: false, ct);

        await AddHeroSlideMatchesAsync(connection, refs, media.SkpdId, values, ct);
        await AddContentLikeMatchesAsync(connection, refs, "berita", "galeri", "skpd_id", media.SkpdId, values, hasDeletedAt: true, ct);
        await AddContentLikeMatchesAsync(connection, refs, "berita", "content", "skpd_id", media.SkpdId, values, hasDeletedAt: true, ct);
        await AddContentLikeMatchesAsync(connection, refs, "pages", "content", "skpd_id", media.SkpdId, values, hasDeletedAt: true, ct);
        await AddContentLikeMatchesAsync(connection, refs, "skpd_sections", "content_data", "skpd_id", media.SkpdId, values, hasDeletedAt: false, ct);
        await AddContentLikeMatchesAsync(connection, refs, "skpd_widgets", "config", "skpd_id", media.SkpdId, values, hasDeletedAt: false, ct);

        // Global template/portal references are shown only to callers already authorized for the media owner.
        await AddGlobalColumnMatchesAsync(connection, refs, "templates", "preview_image", values, ct);
        await AddGlobalColumnMatchesAsync(connection, refs, "setting_hero_slides", "image_url", values, ct);

        return refs.Take(MaxReferences).ToArray();
    }

    private static async Task AddColumnMatchesAsync(
        MySqlConnection connection,
        List<MediaReference> refs,
        string table,
        string field,
        string tenantColumn,
        int skpdId,
        string[] values,
        bool hasDeletedAt,
        CancellationToken ct)
    {
        if (refs.Count >= MaxReferences)
            return;

        await using var cmd = connection.CreateCommand();
        var deletedClause = hasDeletedAt ? "AND deleted_at IS NULL" : "";
        cmd.CommandText = $"""
            SELECT id
            FROM {table}
            WHERE {tenantColumn} = @skpdId
              AND {field} IN ({BuildInParams(cmd, values)})
              {deletedClause}
            LIMIT @limit
            """;
        cmd.Parameters.AddWithValue("@skpdId", skpdId);
        cmd.Parameters.AddWithValue("@limit", MaxReferences - refs.Count);
        await AddRefsAsync(cmd, refs, table, field, ct);
    }

    private static async Task AddGlobalColumnMatchesAsync(
        MySqlConnection connection,
        List<MediaReference> refs,
        string table,
        string field,
        string[] values,
        CancellationToken ct)
    {
        if (refs.Count >= MaxReferences)
            return;

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT id
            FROM {table}
            WHERE {field} IN ({BuildInParams(cmd, values)})
            LIMIT @limit
            """;
        cmd.Parameters.AddWithValue("@limit", MaxReferences - refs.Count);
        await AddRefsAsync(cmd, refs, table, field, ct);
    }

    private static async Task AddHeroSlideMatchesAsync(
        MySqlConnection connection,
        List<MediaReference> refs,
        int skpdId,
        string[] values,
        CancellationToken ct)
    {
        if (refs.Count >= MaxReferences)
            return;

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT s.id
            FROM skpd_hero_slides s
            INNER JOIN skpd_hero_settings h ON h.id = s.hero_setting_id
            WHERE h.skpd_id = @skpdId
              AND s.image_url IN ({BuildInParams(cmd, values)})
            LIMIT @limit
            """;
        cmd.Parameters.AddWithValue("@skpdId", skpdId);
        cmd.Parameters.AddWithValue("@limit", MaxReferences - refs.Count);
        await AddRefsAsync(cmd, refs, "skpd_hero_slides", "image_url", ct);
    }

    private static async Task AddContentLikeMatchesAsync(
        MySqlConnection connection,
        List<MediaReference> refs,
        string table,
        string field,
        string tenantColumn,
        int skpdId,
        string[] values,
        bool hasDeletedAt,
        CancellationToken ct)
    {
        if (refs.Count >= MaxReferences)
            return;

        await using var cmd = connection.CreateCommand();
        var conditions = values.Select((_, i) => $"{field} LIKE @like{i}").ToArray();
        var deletedClause = hasDeletedAt ? "AND deleted_at IS NULL" : "";
        cmd.CommandText = $"""
            SELECT id
            FROM {table}
            WHERE {tenantColumn} = @skpdId
              AND ({string.Join(" OR ", conditions)})
              {deletedClause}
            LIMIT @limit
            """;
        cmd.Parameters.AddWithValue("@skpdId", skpdId);
        cmd.Parameters.AddWithValue("@limit", MaxReferences - refs.Count);
        for (var i = 0; i < values.Length; i++)
            cmd.Parameters.AddWithValue($"@like{i}", $"%{values[i]}%");
        await AddRefsAsync(cmd, refs, table, field, ct);
    }

    private static string BuildInParams(MySqlCommand cmd, string[] values)
    {
        var names = new List<string>();
        for (var i = 0; i < values.Length; i++)
        {
            var name = $"@value{i}";
            cmd.Parameters.AddWithValue(name, values[i]);
            names.Add(name);
        }
        return string.Join(", ", names);
    }

    private static async Task AddRefsAsync(
        MySqlCommand cmd,
        List<MediaReference> refs,
        string table,
        string field,
        CancellationToken ct)
    {
        try
        {
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct) && refs.Count < MaxReferences)
            {
                refs.Add(new MediaReference
                {
                    EntityType = table,
                    EntityId = reader.GetInt64("id"),
                    Field = field
                });
            }
        }
        catch (MySqlException ex) when (ex.Number is 1054 or 1146)
        {
            refs.Add(new MediaReference
            {
                EntityType = table,
                EntityId = 0,
                Field = $"{field}:scan_unavailable"
            });
        }
    }
}
