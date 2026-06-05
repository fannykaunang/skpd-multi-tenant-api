using System.Text.Json;
using MySqlConnector;
using skpd_multi_tenant_api.Models;

namespace skpd_multi_tenant_api.Services;

public interface ISectionDefinitionService
{
    Task<IReadOnlyList<SectionDefinition>> GetAllAsync(bool activeOnly = false, CancellationToken ct = default);
    Task<SectionDefinition?> GetByIdAsync(int id, CancellationToken ct = default);
    Task<SectionDefinitionUsage?> GetUsageAsync(int id, CancellationToken ct = default);
    Task<SectionDefinition> CreateAsync(CreateSectionDefinitionRequest request, CancellationToken ct = default);
    Task<SectionDefinition?> UpdateAsync(int id, UpdateSectionDefinitionRequest request, CancellationToken ct = default);
    Task<bool> DeactivateAsync(int id, CancellationToken ct = default);
}

public sealed class SectionDefinitionService(IMySqlConnectionFactory connectionFactory)
    : ISectionDefinitionService
{
    public async Task<IReadOnlyList<SectionDefinition>> GetAllAsync(
        bool activeOnly = false,
        CancellationToken ct = default)
    {
        var items = new List<SectionDefinition>();
        await using var conn = await connectionFactory.CreateOpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = activeOnly
            ? """
              SELECT id, section_code, display_name, renderer_key, data_source_key,
                     default_limit, config_schema, is_active, created_at, updated_at
              FROM section_definitions
              WHERE is_active = 1
              ORDER BY display_name, section_code
              """
            : """
              SELECT id, section_code, display_name, renderer_key, data_source_key,
                     default_limit, config_schema, is_active, created_at, updated_at
              FROM section_definitions
              ORDER BY is_active DESC, display_name, section_code
              """;

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            items.Add(MapDefinition(reader));

        return items;
    }

    public async Task<SectionDefinition?> GetByIdAsync(int id, CancellationToken ct = default)
    {
        await using var conn = await connectionFactory.CreateOpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, section_code, display_name, renderer_key, data_source_key,
                   default_limit, config_schema, is_active, created_at, updated_at
            FROM section_definitions
            WHERE id = @id
            LIMIT 1
            """;
        cmd.Parameters.AddWithValue("@id", id);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? MapDefinition(reader) : null;
    }

    public async Task<SectionDefinitionUsage?> GetUsageAsync(int id, CancellationToken ct = default)
    {
        await using var conn = await connectionFactory.CreateOpenConnectionAsync(ct);
        var identity = await GetDefinitionIdentityAsync(conn, id, ct);
        if (identity is null)
            return null;

        var usage = new SectionDefinitionUsage
        {
            SectionDefinitionId = id,
            SectionCode = identity.SectionCode,
            TemplateSectionCount = await CountUsageAsync(conn, "template_sections", identity.SectionCode, ct),
            SkpdSectionCount = await CountUsageAsync(conn, "skpd_sections", identity.SectionCode, ct)
        };

        usage.TemplateSections.AddRange(
            await GetTemplateSectionUsageSamplesAsync(conn, identity.SectionCode, ct));
        usage.SkpdSections.AddRange(
            await GetSkpdSectionUsageSamplesAsync(conn, identity.SectionCode, ct));

        return usage;
    }

    public async Task<SectionDefinition> CreateAsync(
        CreateSectionDefinitionRequest request,
        CancellationToken ct = default)
    {
        ValidateCreate(request);

        await using var conn = await connectionFactory.CreateOpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO section_definitions
                (section_code, display_name, renderer_key, data_source_key,
                 default_limit, config_schema, is_active, created_at)
            VALUES
                (@sectionCode, @displayName, @rendererKey, @dataSourceKey,
                 @defaultLimit, @configSchema, @isActive, CURRENT_TIMESTAMP);
            SELECT LAST_INSERT_ID();
            """;
        AddCreateParams(cmd, request);

        try
        {
            var newId = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
            return await GetByIdAsync(newId, ct)
                ?? throw new InvalidOperationException("Gagal membaca definisi section setelah create.");
        }
        catch (MySqlException ex) when (ex.Number == 1062)
        {
            throw new InvalidOperationException(
                $"Section code '{request.SectionCode.Trim()}' sudah terdaftar.");
        }
    }

    public async Task<SectionDefinition?> UpdateAsync(
        int id,
        UpdateSectionDefinitionRequest request,
        CancellationToken ct = default)
    {
        ValidateUpdate(request);

        await using var conn = await connectionFactory.CreateOpenConnectionAsync(ct);
        var identity = await GetDefinitionIdentityAsync(conn, id, ct);
        if (identity is null)
            return null;

        if (identity.IsActive && !request.IsActive)
            await EnsureCanDeactivateAsync(conn, identity.SectionCode, ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE section_definitions
            SET display_name = @displayName,
                renderer_key = @rendererKey,
                data_source_key = @dataSourceKey,
                default_limit = @defaultLimit,
                config_schema = @configSchema,
                is_active = @isActive,
                updated_at = CURRENT_TIMESTAMP
            WHERE id = @id
            """;
        cmd.Parameters.AddWithValue("@id", id);
        AddUpdateParams(cmd, request);

        var rows = await cmd.ExecuteNonQueryAsync(ct);
        return rows > 0 ? await GetByIdAsync(id, ct) : null;
    }

    public async Task<bool> DeactivateAsync(int id, CancellationToken ct = default)
    {
        await using var conn = await connectionFactory.CreateOpenConnectionAsync(ct);
        var identity = await GetDefinitionIdentityAsync(conn, id, ct);
        if (identity is null)
            return false;

        await EnsureCanDeactivateAsync(conn, identity.SectionCode, ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE section_definitions
            SET is_active = 0,
                updated_at = CURRENT_TIMESTAMP
            WHERE id = @id
            """;
        cmd.Parameters.AddWithValue("@id", id);
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    private static void ValidateCreate(CreateSectionDefinitionRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.SectionCode))
            throw new InvalidOperationException("sectionCode wajib diisi.");

        ValidateUpdate(new UpdateSectionDefinitionRequest
        {
            DisplayName = request.DisplayName,
            RendererKey = request.RendererKey,
            DataSourceKey = request.DataSourceKey,
            DefaultLimit = request.DefaultLimit,
            ConfigSchema = request.ConfigSchema,
            IsActive = request.IsActive
        });
    }

    private static void ValidateUpdate(UpdateSectionDefinitionRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.DisplayName))
            throw new InvalidOperationException("displayName wajib diisi.");
        if (string.IsNullOrWhiteSpace(request.RendererKey))
            throw new InvalidOperationException("rendererKey wajib diisi.");
        if (string.IsNullOrWhiteSpace(request.DataSourceKey))
            throw new InvalidOperationException("dataSourceKey wajib diisi.");
        if (request.DefaultLimit is <= 0)
            throw new InvalidOperationException("defaultLimit harus lebih besar dari 0 jika diisi.");
    }

    private static void AddCreateParams(MySqlCommand cmd, CreateSectionDefinitionRequest request)
    {
        cmd.Parameters.AddWithValue("@sectionCode", request.SectionCode.Trim());
        cmd.Parameters.AddWithValue("@displayName", request.DisplayName.Trim());
        cmd.Parameters.AddWithValue("@rendererKey", request.RendererKey.Trim());
        cmd.Parameters.AddWithValue("@dataSourceKey", request.DataSourceKey.Trim());
        cmd.Parameters.AddWithValue("@defaultLimit", request.DefaultLimit.HasValue ? request.DefaultLimit.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("@configSchema", SerializeJson(request.ConfigSchema));
        cmd.Parameters.AddWithValue("@isActive", request.IsActive ? 1 : 0);
    }

    private static void AddUpdateParams(MySqlCommand cmd, UpdateSectionDefinitionRequest request)
    {
        cmd.Parameters.AddWithValue("@displayName", request.DisplayName.Trim());
        cmd.Parameters.AddWithValue("@rendererKey", request.RendererKey.Trim());
        cmd.Parameters.AddWithValue("@dataSourceKey", request.DataSourceKey.Trim());
        cmd.Parameters.AddWithValue("@defaultLimit", request.DefaultLimit.HasValue ? request.DefaultLimit.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("@configSchema", SerializeJson(request.ConfigSchema));
        cmd.Parameters.AddWithValue("@isActive", request.IsActive ? 1 : 0);
    }

    private static object SerializeJson(JsonElement? value)
    {
        return value.HasValue
            ? JsonSerializer.Serialize(value.Value)
            : DBNull.Value;
    }

    private static SectionDefinition MapDefinition(MySqlDataReader reader) => new()
    {
        Id = reader.GetInt32(reader.GetOrdinal("id")),
        SectionCode = reader.GetString(reader.GetOrdinal("section_code")),
        DisplayName = reader.GetString(reader.GetOrdinal("display_name")),
        RendererKey = reader.GetString(reader.GetOrdinal("renderer_key")),
        DataSourceKey = reader.GetString(reader.GetOrdinal("data_source_key")),
        DefaultLimit = reader.IsDBNull(reader.GetOrdinal("default_limit"))
            ? null
            : reader.GetInt32(reader.GetOrdinal("default_limit")),
        ConfigSchema = ReadJson(reader, "config_schema"),
        IsActive = reader.GetBoolean(reader.GetOrdinal("is_active")),
        CreatedAt = reader.IsDBNull(reader.GetOrdinal("created_at"))
            ? null
            : reader.GetDateTime(reader.GetOrdinal("created_at")),
        UpdatedAt = reader.IsDBNull(reader.GetOrdinal("updated_at"))
            ? null
            : reader.GetDateTime(reader.GetOrdinal("updated_at"))
    };

    private static async Task<SectionDefinitionIdentity?> GetDefinitionIdentityAsync(
        MySqlConnection conn,
        int id,
        CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT section_code, is_active
            FROM section_definitions
            WHERE id = @id
            LIMIT 1
            """;
        cmd.Parameters.AddWithValue("@id", id);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return null;

        return new SectionDefinitionIdentity
        {
            SectionCode = reader.GetString(reader.GetOrdinal("section_code")),
            IsActive = reader.GetBoolean(reader.GetOrdinal("is_active"))
        };
    }

    private static async Task EnsureCanDeactivateAsync(
        MySqlConnection conn,
        string sectionCode,
        CancellationToken ct)
    {
        var templateSectionCount = await CountUsageAsync(conn, "template_sections", sectionCode, ct);
        var skpdSectionCount = await CountUsageAsync(conn, "skpd_sections", sectionCode, ct);
        if (templateSectionCount == 0 && skpdSectionCount == 0)
            return;

        throw new InvalidOperationException(
            BuildDeactivationBlockedMessage(sectionCode, templateSectionCount, skpdSectionCount));
    }

    private static async Task<int> CountUsageAsync(
        MySqlConnection conn,
        string tableName,
        string sectionCode,
        CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT COUNT(*)
            FROM `{tableName}`
            WHERE section_code = @sectionCode
            """;
        cmd.Parameters.AddWithValue("@sectionCode", sectionCode);

        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
    }

    private static async Task<List<SectionDefinitionUsageReference>> GetTemplateSectionUsageSamplesAsync(
        MySqlConnection conn,
        string sectionCode,
        CancellationToken ct)
    {
        var items = new List<SectionDefinitionUsageReference>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT ts.id,
                   t.id AS owner_id,
                   t.name AS owner_name,
                   t.code AS owner_code,
                   COALESCE(ts.default_order, 0) AS sort_order
            FROM template_sections ts
            LEFT JOIN templates t ON t.id = ts.template_id
            WHERE ts.section_code = @sectionCode
            ORDER BY t.name, ts.default_order, ts.id
            LIMIT 5
            """;
        cmd.Parameters.AddWithValue("@sectionCode", sectionCode);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            items.Add(MapUsageReference(reader, includeEnabled: false));

        return items;
    }

    private static async Task<List<SectionDefinitionUsageReference>> GetSkpdSectionUsageSamplesAsync(
        MySqlConnection conn,
        string sectionCode,
        CancellationToken ct)
    {
        var items = new List<SectionDefinitionUsageReference>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT ss.id,
                   s.id AS owner_id,
                   s.nama AS owner_name,
                   s.kode AS owner_code,
                   COALESCE(ss.sort_order, 0) AS sort_order,
                   ss.is_enabled
            FROM skpd_sections ss
            LEFT JOIN skpd s ON s.id = ss.skpd_id
            WHERE ss.section_code = @sectionCode
            ORDER BY s.nama, ss.sort_order, ss.id
            LIMIT 5
            """;
        cmd.Parameters.AddWithValue("@sectionCode", sectionCode);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            items.Add(MapUsageReference(reader, includeEnabled: true));

        return items;
    }

    private static SectionDefinitionUsageReference MapUsageReference(
        MySqlDataReader reader,
        bool includeEnabled)
    {
        return new SectionDefinitionUsageReference
        {
            Id = reader.GetInt32(reader.GetOrdinal("id")),
            OwnerId = reader.IsDBNull(reader.GetOrdinal("owner_id"))
                ? 0
                : reader.GetInt32(reader.GetOrdinal("owner_id")),
            OwnerName = reader.IsDBNull(reader.GetOrdinal("owner_name"))
                ? "-"
                : reader.GetString(reader.GetOrdinal("owner_name")),
            OwnerCode = reader.IsDBNull(reader.GetOrdinal("owner_code"))
                ? null
                : reader.GetString(reader.GetOrdinal("owner_code")),
            SortOrder = reader.GetInt32(reader.GetOrdinal("sort_order")),
            IsEnabled = includeEnabled && !reader.IsDBNull(reader.GetOrdinal("is_enabled"))
                ? reader.GetBoolean(reader.GetOrdinal("is_enabled"))
                : null
        };
    }

    public static string BuildDeactivationBlockedMessage(
        string sectionCode,
        int templateSectionCount,
        int skpdSectionCount)
    {
        return
            $"Definisi section '{sectionCode}' masih dipakai oleh {templateSectionCount} template_sections " +
            $"dan {skpdSectionCount} skpd_sections. Lepaskan pemakaiannya terlebih dahulu sebelum dinonaktifkan.";
    }

    private static JsonElement? ReadJson(MySqlDataReader reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        if (reader.IsDBNull(ordinal))
            return null;

        var rawJson = reader.GetString(ordinal);
        if (string.IsNullOrWhiteSpace(rawJson))
            return null;

        try
        {
            using var document = JsonDocument.Parse(rawJson);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed class SectionDefinitionIdentity
    {
        public string SectionCode { get; set; } = string.Empty;
        public bool IsActive { get; set; }
    }
}
