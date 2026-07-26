using System.Text.Json;
using MySqlConnector;
using skpd_multi_tenant_api.Models;

namespace skpd_multi_tenant_api.Services;

public interface ICustomCssService
{
    Task<CustomCssCurrentResponse?> GetCurrentAsync(int skpdId, CancellationToken ct = default);
    Task<IReadOnlyList<CustomCssRevisionMetadata>> GetRevisionsAsync(int skpdId, CancellationToken ct = default);
    Task<CustomCssPublishResult> PublishAsync(int skpdId, long? userId, CustomCssValidationResult validation, long? rolledBackFromId = null, CancellationToken ct = default);
    Task<CustomCssPublishResult?> RollbackAsync(int skpdId, long? userId, long revisionId, ICustomCssValidationService validator, CancellationToken ct = default);
}

public sealed class CustomCssVersionConflictException : Exception;
public sealed class CustomCssMigrationRequiredException : Exception;

public sealed class CustomCssService(IMySqlConnectionFactory connectionFactory) : ICustomCssService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<CustomCssCurrentResponse?> GetCurrentAsync(int skpdId, CancellationToken ct = default)
    {
        await using var connection = await connectionFactory.CreateOpenConnectionAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT st.skpd_id, st.template_id, st.custom_css_version, st.custom_css_hash,
                   st.custom_css_updated_at, r.source_css, r.validation_summary
            FROM skpd_templates st
            LEFT JOIN skpd_template_css_revisions r
              ON r.skpd_template_id = st.id AND r.version = st.custom_css_version
            WHERE st.skpd_id = @skpdId
            LIMIT 1
            """;
        command.Parameters.AddWithValue("@skpdId", skpdId);
        try
        {
            await using var reader = await command.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return null;
            return new CustomCssCurrentResponse
            {
                SkpdId = reader.GetInt32("skpd_id"),
                TemplateId = reader.GetInt32("template_id"),
                SourceCss = reader.IsDBNull(reader.GetOrdinal("source_css")) ? string.Empty : reader.GetString("source_css"),
                Version = reader.GetInt32("custom_css_version"),
                CssHash = reader.IsDBNull(reader.GetOrdinal("custom_css_hash")) ? null : reader.GetString("custom_css_hash"),
                UpdatedAt = reader.IsDBNull(reader.GetOrdinal("custom_css_updated_at")) ? null : reader.GetDateTime("custom_css_updated_at"),
                ValidationSummary = ReadSummary(reader, "validation_summary")
            };
        }
        catch (MySqlException ex) when (ex.Number is 1054 or 1146)
        {
            throw new CustomCssMigrationRequiredException();
        }
    }

    public async Task<IReadOnlyList<CustomCssRevisionMetadata>> GetRevisionsAsync(int skpdId, CancellationToken ct = default)
    {
        var items = new List<CustomCssRevisionMetadata>();
        await using var connection = await connectionFactory.CreateOpenConnectionAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT r.id, r.version, r.css_hash, r.status, r.validation_summary,
                   r.created_by, u.username AS created_by_name, r.created_at,
                   r.published_at, r.rolled_back_from_id
            FROM skpd_template_css_revisions r
            LEFT JOIN users u ON u.id = r.created_by
            WHERE r.skpd_id = @skpdId
            ORDER BY r.version DESC
            LIMIT 50
            """;
        command.Parameters.AddWithValue("@skpdId", skpdId);
        try
        {
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var summary = ReadSummary(reader, "validation_summary") ?? new CustomCssValidationSummary();
                items.Add(new CustomCssRevisionMetadata
                {
                    Id = reader.GetInt64("id"),
                    Version = reader.GetInt32("version"),
                    CssHash = reader.GetString("css_hash"),
                    Status = reader.GetString("status"),
                    SourceBytes = summary.SourceBytes,
                    CompiledBytes = summary.CompiledBytes,
                    CreatedBy = reader.IsDBNull(reader.GetOrdinal("created_by")) ? null : reader.GetInt64("created_by"),
                    CreatedByName = reader.IsDBNull(reader.GetOrdinal("created_by_name")) ? null : reader.GetString("created_by_name"),
                    CreatedAt = reader.GetDateTime("created_at"),
                    PublishedAt = reader.IsDBNull(reader.GetOrdinal("published_at")) ? null : reader.GetDateTime("published_at"),
                    RolledBackFromId = reader.IsDBNull(reader.GetOrdinal("rolled_back_from_id")) ? null : reader.GetInt64("rolled_back_from_id")
                });
            }
            return items;
        }
        catch (MySqlException ex) when (ex.Number == 1146)
        {
            throw new CustomCssMigrationRequiredException();
        }
    }

    public async Task<CustomCssPublishResult> PublishAsync(
        int skpdId,
        long? userId,
        CustomCssValidationResult validation,
        long? rolledBackFromId = null,
        CancellationToken ct = default)
    {
        if (!validation.Valid || validation.CompiledCss is null || validation.CssHash is null)
            throw new ArgumentException("Validation result wajib valid.", nameof(validation));

        await using var connection = await connectionFactory.CreateOpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        try
        {
            var active = await LockActiveAsync(connection, transaction, skpdId, ct)
                ?? throw new InvalidOperationException("Template SKPD belum tersedia.");

            if (string.Equals(active.CssHash, validation.CssHash, StringComparison.Ordinal))
            {
                await transaction.RollbackAsync(ct);
                return BuildResult(active, validation, true, null, rolledBackFromId);
            }

            var nextVersion = active.Version + 1;
            long revisionId;
            await using (var insert = connection.CreateCommand())
            {
                insert.Transaction = transaction;
                insert.CommandText = """
                    INSERT INTO skpd_template_css_revisions
                        (skpd_id, skpd_template_id, version, source_css, compiled_css, css_hash,
                         validation_summary, status, created_by, published_at, rolled_back_from_id)
                    VALUES
                        (@skpdId, @templateSettingId, @version, @sourceCss, @compiledCss, @cssHash,
                         @summary, 'published', @createdBy, UTC_TIMESTAMP(), @rolledBackFromId);
                    SELECT LAST_INSERT_ID();
                    """;
                insert.Parameters.AddWithValue("@skpdId", skpdId);
                insert.Parameters.AddWithValue("@templateSettingId", active.SettingId);
                insert.Parameters.AddWithValue("@version", nextVersion);
                insert.Parameters.AddWithValue("@sourceCss", validation.SourceCss);
                insert.Parameters.AddWithValue("@compiledCss", validation.CompiledCss);
                insert.Parameters.AddWithValue("@cssHash", validation.CssHash);
                insert.Parameters.AddWithValue("@summary", JsonSerializer.Serialize(validation.Summary, JsonOptions));
                insert.Parameters.AddWithValue("@createdBy", userId.HasValue ? userId.Value : DBNull.Value);
                insert.Parameters.AddWithValue("@rolledBackFromId", rolledBackFromId.HasValue ? rolledBackFromId.Value : DBNull.Value);
                revisionId = Convert.ToInt64(await insert.ExecuteScalarAsync(ct));
            }

            await using (var update = connection.CreateCommand())
            {
                update.Transaction = transaction;
                update.CommandText = """
                    UPDATE skpd_templates
                    SET custom_css = @compiledCss,
                        custom_css_hash = @cssHash,
                        custom_css_version = @version,
                        custom_css_updated_at = UTC_TIMESTAMP(),
                        updated_at = UTC_TIMESTAMP()
                    WHERE id = @id AND skpd_id = @skpdId
                    """;
                update.Parameters.AddWithValue("@compiledCss", validation.CompiledCss);
                update.Parameters.AddWithValue("@cssHash", validation.CssHash);
                update.Parameters.AddWithValue("@version", nextVersion);
                update.Parameters.AddWithValue("@id", active.SettingId);
                update.Parameters.AddWithValue("@skpdId", skpdId);
                if (await update.ExecuteNonQueryAsync(ct) != 1)
                    throw new InvalidOperationException("Active CSS tidak dapat diperbarui.");
            }

            await transaction.CommitAsync(ct);
            active.Version = nextVersion;
            active.CssHash = validation.CssHash;
            return BuildResult(active, validation, false, revisionId, rolledBackFromId);
        }
        catch (MySqlException ex) when (ex.Number == 1062)
        {
            await transaction.RollbackAsync(ct);
            throw new CustomCssVersionConflictException();
        }
        catch (MySqlException ex) when (ex.Number is 1054 or 1146)
        {
            await transaction.RollbackAsync(ct);
            throw new CustomCssMigrationRequiredException();
        }
        catch
        {
            await transaction.RollbackAsync(ct);
            throw;
        }
    }

    public async Task<CustomCssPublishResult?> RollbackAsync(
        int skpdId,
        long? userId,
        long revisionId,
        ICustomCssValidationService validator,
        CancellationToken ct = default)
    {
        string? source;
        await using (var connection = await connectionFactory.CreateOpenConnectionAsync(ct))
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT source_css FROM skpd_template_css_revisions WHERE id = @id AND skpd_id = @skpdId LIMIT 1";
            command.Parameters.AddWithValue("@id", revisionId);
            command.Parameters.AddWithValue("@skpdId", skpdId);
            source = await command.ExecuteScalarAsync(ct) as string;
        }
        if (source is null) return null;
        var validation = validator.ValidateAndCompile(source);
        if (!validation.Valid) throw new InvalidOperationException("Source revision tidak lagi lolos policy CSS saat ini.");
        return await PublishAsync(skpdId, userId, validation, revisionId, ct);
    }

    private static async Task<ActiveTemplate?> LockActiveAsync(MySqlConnection connection, MySqlTransaction transaction, int skpdId, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT st.id, st.template_id, st.custom_css_version, st.custom_css_hash, s.domain
            FROM skpd_templates st
            INNER JOIN skpd s ON s.id = st.skpd_id
            WHERE st.skpd_id = @skpdId AND s.is_active = 1 AND s.deleted_at IS NULL
            LIMIT 1 FOR UPDATE
            """;
        command.Parameters.AddWithValue("@skpdId", skpdId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return new ActiveTemplate
        {
            SettingId = reader.GetInt32("id"),
            SkpdId = skpdId,
            TemplateId = reader.GetInt32("template_id"),
            Domain = reader.GetString("domain"),
            Version = reader.GetInt32(reader.GetOrdinal("custom_css_version")),
            CssHash = reader.IsDBNull(reader.GetOrdinal("custom_css_hash")) ? null : reader.GetString("custom_css_hash")
        };
    }

    private static CustomCssPublishResult BuildResult(ActiveTemplate active, CustomCssValidationResult validation, bool noChange, long? revisionId, long? rolledBackFromId) =>
        new()
        {
            NoChange = noChange,
            RevisionId = revisionId,
            SkpdId = active.SkpdId,
            TemplateId = active.TemplateId,
            Domain = active.Domain,
            Version = active.Version,
            CssHash = validation.CssHash!,
            Summary = validation.Summary,
            RolledBackFromId = rolledBackFromId
        };

    private static CustomCssValidationSummary? ReadSummary(System.Data.Common.DbDataReader reader, string column)
    {
        if (reader.IsDBNull(reader.GetOrdinal(column))) return null;
        try { return JsonSerializer.Deserialize<CustomCssValidationSummary>(reader.GetString(reader.GetOrdinal(column)), JsonOptions); }
        catch (JsonException) { return null; }
    }

    private sealed class ActiveTemplate
    {
        public int SettingId { get; set; }
        public int SkpdId { get; set; }
        public int TemplateId { get; set; }
        public string Domain { get; set; } = string.Empty;
        public int Version { get; set; }
        public string? CssHash { get; set; }
    }
}
