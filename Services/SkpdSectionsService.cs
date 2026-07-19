using System.Data;
using System.Text.Json;
using System.Text.RegularExpressions;
using MySqlConnector;
using skpd_multi_tenant_api.Models;

namespace skpd_multi_tenant_api.Services;

public interface ISkpdSectionsService
{
    Task<IReadOnlyList<SkpdSection>> GetAllAsync(int skpdId, CancellationToken ct = default);
    Task<IReadOnlyList<SkpdSection>> GetPublicEnabledAsync(int skpdId, CancellationToken ct = default);
    Task<SkpdSection?> GetByIdAsync(int id, CancellationToken ct = default);
    Task<SkpdSection> CreateAsync(int skpdId, CreateSkpdSectionRequest request, CancellationToken ct = default);
    Task<bool> UpdateAsync(int id, UpdateSkpdSectionRequest request, CancellationToken ct = default);
    Task<bool> DeleteAsync(int id, CancellationToken ct = default);
    Task<bool> ReorderAsync(int skpdId, IReadOnlyList<int> orderedSectionIds, CancellationToken ct = default);
}

public sealed class SkpdSectionsService(IMySqlConnectionFactory connectionFactory) : ISkpdSectionsService
{
    private static readonly Regex ConfigKeyRegex = new("^[A-Za-z][A-Za-z0-9_]*$", RegexOptions.Compiled);
    private static readonly HashSet<string> SupportedConfigFieldTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "text",
        "number",
        "boolean",
        "select",
        "textarea"
    };

    public async Task<IReadOnlyList<SkpdSection>> GetAllAsync(int skpdId, CancellationToken ct = default)
    {
        var items = new List<SkpdSection>();
        await using var conn = await connectionFactory.CreateOpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT id, skpd_id, section_code, section_type, is_enabled, sort_order, custom_title, content_data
            FROM skpd_sections
            WHERE skpd_id = @skpdId
            ORDER BY sort_order, id";
        cmd.Parameters.AddWithValue("@skpdId", skpdId);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            items.Add(MapSection(reader));
        }

        return items;
    }

    public async Task<IReadOnlyList<SkpdSection>> GetPublicEnabledAsync(int skpdId, CancellationToken ct = default)
    {
        var items = new List<SkpdSection>();
        await using var conn = await connectionFactory.CreateOpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT ss.id, ss.skpd_id, ss.section_code, ss.section_type,
                   ss.is_enabled, ss.sort_order, ss.custom_title, ss.content_data,
                   sd.renderer_key, sd.data_source_key
            FROM skpd_sections ss
            INNER JOIN section_definitions sd
                ON sd.section_code = ss.section_code
               AND sd.is_active = 1
            WHERE ss.skpd_id = @skpdId
              AND ss.is_enabled = 1
            ORDER BY ss.sort_order ASC, ss.id ASC";
        cmd.Parameters.AddWithValue("@skpdId", skpdId);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var rendererKey = reader.IsDBNull(reader.GetOrdinal("renderer_key"))
                ? null
                : reader.GetString(reader.GetOrdinal("renderer_key"));
            var dataSourceKey = reader.IsDBNull(reader.GetOrdinal("data_source_key"))
                ? null
                : reader.GetString(reader.GetOrdinal("data_source_key"));

            if (PublicSectionContract.IsValidDefinition(rendererKey, dataSourceKey))
                items.Add(MapSection(reader));
        }

        return items;
    }

    public async Task<SkpdSection?> GetByIdAsync(int id, CancellationToken ct = default)
    {
        await using var conn = await connectionFactory.CreateOpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT id, skpd_id, section_code, section_type, is_enabled, sort_order, custom_title, content_data
            FROM skpd_sections
            WHERE id = @id
            LIMIT 1";
        cmd.Parameters.AddWithValue("@id", id);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return null;

        return MapSection(reader);
    }

    public async Task<SkpdSection> CreateAsync(int skpdId, CreateSkpdSectionRequest request, CancellationToken ct = default)
    {
        await using var conn = await connectionFactory.CreateOpenConnectionAsync(ct);
        var contract = await GetDefinitionContractAsync(conn, request.SectionCode, requireActive: true, ct);
        var normalizedContentData = NormalizeContentData(contract, request.ContentData);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO skpd_sections (skpd_id, section_code, section_type, is_enabled, sort_order, custom_title, content_data)
            VALUES (@skpdId, @sectionCode, @sectionType, @isEnabled, @sortOrder, @customTitle, @contentData);
            SELECT LAST_INSERT_ID();";
        cmd.Parameters.AddWithValue("@skpdId", skpdId);
        cmd.Parameters.AddWithValue("@sectionCode", request.SectionCode.Trim());
        cmd.Parameters.AddWithValue("@sectionType", string.IsNullOrWhiteSpace(request.SectionType) ? "default" : request.SectionType);
        cmd.Parameters.AddWithValue("@isEnabled", request.IsEnabled ? 1 : 0);
        cmd.Parameters.AddWithValue("@sortOrder", request.SortOrder);
        cmd.Parameters.AddWithValue("@customTitle", (object?)request.CustomTitle?.Trim() ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@contentData", SerializeContentData(normalizedContentData));

        var insertedId = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
        var item = await GetByIdAsync(insertedId, ct);
        return item ?? throw new InvalidOperationException("Gagal membaca section setelah create.");
    }

    public async Task<bool> UpdateAsync(int id, UpdateSkpdSectionRequest request, CancellationToken ct = default)
    {
        await using var conn = await connectionFactory.CreateOpenConnectionAsync(ct);
        var existingSectionCode = await GetExistingSectionCodeAsync(conn, id, ct);
        if (existingSectionCode is null)
            return false;

        var isSameSectionCode = string.Equals(
            existingSectionCode,
            request.SectionCode.Trim(),
            StringComparison.OrdinalIgnoreCase);
        var contract = await GetDefinitionContractAsync(conn, request.SectionCode, requireActive: !isSameSectionCode, ct);
        var normalizedContentData = NormalizeContentData(contract, request.ContentData);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            UPDATE skpd_sections
            SET section_code = @sectionCode,
                section_type = @sectionType,
                is_enabled   = @isEnabled,
                sort_order   = @sortOrder,
                custom_title = @customTitle,
                content_data = @contentData
            WHERE id = @id";
        cmd.Parameters.AddWithValue("@id", id);
        cmd.Parameters.AddWithValue("@sectionCode", request.SectionCode.Trim());
        cmd.Parameters.AddWithValue("@sectionType", string.IsNullOrWhiteSpace(request.SectionType) ? "default" : request.SectionType);
        cmd.Parameters.AddWithValue("@isEnabled", request.IsEnabled ? 1 : 0);
        cmd.Parameters.AddWithValue("@sortOrder", request.SortOrder);
        cmd.Parameters.AddWithValue("@customTitle", (object?)request.CustomTitle?.Trim() ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@contentData", SerializeContentData(normalizedContentData));

        var affected = await cmd.ExecuteNonQueryAsync(ct);
        return affected > 0;
    }

    public async Task<bool> DeleteAsync(int id, CancellationToken ct = default)
    {
        await using var conn = await connectionFactory.CreateOpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM skpd_sections WHERE id = @id";
        cmd.Parameters.AddWithValue("@id", id);
        var affected = await cmd.ExecuteNonQueryAsync(ct);
        return affected > 0;
    }

    public async Task<bool> ReorderAsync(int skpdId, IReadOnlyList<int> orderedSectionIds, CancellationToken ct = default)
    {
        if (orderedSectionIds.Count == 0) return true;

        await using var conn = await connectionFactory.CreateOpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        try
        {
            // Validate all IDs belong to requested SKPD.
            await using (var validateCmd = conn.CreateCommand())
            {
                validateCmd.Transaction = tx;
                validateCmd.CommandText = $@"
                    SELECT COUNT(*)
                    FROM skpd_sections
                    WHERE skpd_id = @skpdId
                      AND id IN ({string.Join(",", orderedSectionIds.Select((_, i) => $"@id{i}"))})";
                validateCmd.Parameters.AddWithValue("@skpdId", skpdId);
                for (var i = 0; i < orderedSectionIds.Count; i++)
                {
                    validateCmd.Parameters.AddWithValue($"@id{i}", orderedSectionIds[i]);
                }

                var count = Convert.ToInt32(await validateCmd.ExecuteScalarAsync(ct));
                if (count != orderedSectionIds.Count)
                {
                    await tx.RollbackAsync(ct);
                    return false;
                }
            }

            for (var i = 0; i < orderedSectionIds.Count; i++)
            {
                await using var updateCmd = conn.CreateCommand();
                updateCmd.Transaction = tx;
                updateCmd.CommandText = @"
                    UPDATE skpd_sections
                    SET sort_order = @sortOrder
                    WHERE id = @id AND skpd_id = @skpdId";
                updateCmd.Parameters.AddWithValue("@sortOrder", i + 1);
                updateCmd.Parameters.AddWithValue("@id", orderedSectionIds[i]);
                updateCmd.Parameters.AddWithValue("@skpdId", skpdId);
                await updateCmd.ExecuteNonQueryAsync(ct);
            }

            await tx.CommitAsync(ct);
            return true;
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }

    private static SkpdSection MapSection(System.Data.Common.DbDataReader reader)
    {
        return new SkpdSection
        {
            Id          = reader.GetInt32("id"),
            SkpdId      = reader.GetInt32("skpd_id"),
            SectionCode = reader.IsDBNull(reader.GetOrdinal("section_code"))  ? string.Empty : reader.GetString("section_code"),
            SectionType = reader.IsDBNull(reader.GetOrdinal("section_type"))  ? "default"    : reader.GetString("section_type"),
            IsEnabled   = reader.GetBoolean("is_enabled"),
            SortOrder   = reader.GetInt32("sort_order"),
            CustomTitle = reader.IsDBNull(reader.GetOrdinal("custom_title"))  ? null         : reader.GetString("custom_title"),
            ContentData = reader.IsDBNull(reader.GetOrdinal("content_data"))  ? null         : JsonSerializer.Deserialize<JsonElement?>(reader.GetString("content_data")),
        };
    }

    private static async Task<string?> GetExistingSectionCodeAsync(
        MySqlConnection conn,
        int id,
        CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT section_code
            FROM skpd_sections
            WHERE id = @id
            LIMIT 1
            """;
        cmd.Parameters.AddWithValue("@id", id);

        var raw = await cmd.ExecuteScalarAsync(ct);
        return raw is null or DBNull ? null : Convert.ToString(raw);
    }

    private static async Task<SectionDefinitionContract> GetDefinitionContractAsync(
        MySqlConnection conn,
        string sectionCode,
        bool requireActive,
        CancellationToken ct)
    {
        var trimmedCode = sectionCode.Trim();
        if (string.IsNullOrWhiteSpace(trimmedCode))
            throw new InvalidOperationException("sectionCode wajib diisi.");

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT section_code, display_name, config_schema, is_active
            FROM section_definitions
            WHERE section_code = @sectionCode
            LIMIT 1
            """;
        cmd.Parameters.AddWithValue("@sectionCode", trimmedCode);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            throw new InvalidOperationException($"Definisi section '{trimmedCode}' tidak ditemukan.");

        var isActive = reader.GetBoolean(reader.GetOrdinal("is_active"));
        if (requireActive && !isActive)
            throw new InvalidOperationException($"Definisi section '{trimmedCode}' tidak aktif.");

        JsonElement? configSchema = null;
        if (!reader.IsDBNull(reader.GetOrdinal("config_schema")))
        {
            try
            {
                using var document = JsonDocument.Parse(reader.GetString(reader.GetOrdinal("config_schema")));
                configSchema = document.RootElement.Clone();
            }
            catch (JsonException)
            {
                throw new InvalidOperationException(
                    $"Config schema untuk section '{trimmedCode}' tidak valid.");
            }
        }

        var contract = new SectionDefinitionContract
        {
            SectionCode = reader.GetString(reader.GetOrdinal("section_code")),
            DisplayName = reader.GetString(reader.GetOrdinal("display_name")),
            ConfigSchema = configSchema,
            IsActive = isActive
        };

        ValidateDefinitionSchema(contract);
        return contract;
    }

    private static JsonElement? NormalizeContentData(
        SectionDefinitionContract contract,
        JsonElement? contentData)
    {
        var fields = GetConfigFields(contract.ConfigSchema);
        if (fields.Count == 0)
            return contentData;

        var source = contentData is { ValueKind: JsonValueKind.Object } value
            ? value
            : default(JsonElement?);
        var normalized = new Dictionary<string, object?>(StringComparer.Ordinal);

        foreach (var field in fields)
        {
            JsonElement rawValue = default;
            var hasValue = source.HasValue
                           && source.Value.TryGetProperty(field.Key, out rawValue)
                           && !IsEmpty(rawValue);

            object? normalizedValue = null;
            if (hasValue)
            {
                normalizedValue = NormalizeFieldValue(field, rawValue);
            }
            else if (field.DefaultValue.HasValue && !IsEmpty(field.DefaultValue.Value))
            {
                normalizedValue = NormalizeFieldValue(field, field.DefaultValue.Value);
            }
            else if (field.Required)
            {
                throw new InvalidOperationException($"{field.Label} wajib diisi.");
            }

            if (normalizedValue is not null)
                normalized[field.Key] = normalizedValue;
        }

        if (normalized.Count == 0)
            return null;

        return JsonSerializer.SerializeToElement(normalized);
    }

    private static object? NormalizeFieldValue(ConfigFieldDefinition field, JsonElement rawValue)
    {
        return field.Type switch
        {
            "number" => NormalizeNumber(field, rawValue),
            "boolean" => NormalizeBoolean(field, rawValue),
            "select" => NormalizeSelect(field, rawValue),
            "text" or "textarea" => NormalizeString(field, rawValue),
            _ => throw new InvalidOperationException($"Type config '{field.Type}' tidak didukung.")
        };
    }

    private static object NormalizeNumber(ConfigFieldDefinition field, JsonElement rawValue)
    {
        if (rawValue.ValueKind == JsonValueKind.Number && rawValue.TryGetDecimal(out var number))
            return number;

        if (rawValue.ValueKind == JsonValueKind.String
            && decimal.TryParse(rawValue.GetString(), out number))
        {
            return number;
        }

        throw new InvalidOperationException($"{field.Label} harus berupa angka.");
    }

    private static object NormalizeBoolean(ConfigFieldDefinition field, JsonElement rawValue)
    {
        if (rawValue.ValueKind == JsonValueKind.True)
            return true;
        if (rawValue.ValueKind == JsonValueKind.False)
            return false;

        if (rawValue.ValueKind == JsonValueKind.String
            && bool.TryParse(rawValue.GetString(), out var value))
        {
            return value;
        }

        throw new InvalidOperationException($"{field.Label} harus berupa pilihan aktif/nonaktif.");
    }

    private static object NormalizeSelect(ConfigFieldDefinition field, JsonElement rawValue)
    {
        var value = NormalizeString(field, rawValue);
        if (field.Options.Count > 0 && !field.Options.Contains(value))
            throw new InvalidOperationException($"{field.Label} harus dipilih dari opsi yang tersedia.");

        return value;
    }

    private static string NormalizeString(ConfigFieldDefinition field, JsonElement rawValue)
    {
        if (rawValue.ValueKind == JsonValueKind.String)
            return rawValue.GetString()?.Trim() ?? string.Empty;

        if (rawValue.ValueKind == JsonValueKind.Number
            || rawValue.ValueKind == JsonValueKind.True
            || rawValue.ValueKind == JsonValueKind.False)
        {
            return rawValue.ToString();
        }

        throw new InvalidOperationException($"{field.Label} harus berupa teks.");
    }

    private static void ValidateDefinitionSchema(SectionDefinitionContract contract)
    {
        var schema = contract.ConfigSchema;
        if (!schema.HasValue || schema.Value.ValueKind == JsonValueKind.Null)
            return;

        if (schema.Value.ValueKind != JsonValueKind.Object
            || !schema.Value.TryGetProperty("version", out var version)
            || version.ValueKind != JsonValueKind.Number
            || !version.TryGetInt32(out var versionNumber)
            || versionNumber != 1
            || !schema.Value.TryGetProperty("fields", out var fields)
            || fields.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException(
                $"Config schema untuk section '{contract.SectionCode}' belum memakai format builder.");
        }

        _ = GetConfigFields(schema);
    }

    private static IReadOnlyList<ConfigFieldDefinition> GetConfigFields(JsonElement? schema)
    {
        if (!schema.HasValue || schema.Value.ValueKind == JsonValueKind.Null)
            return [];

        if (schema.Value.ValueKind != JsonValueKind.Object
            || !schema.Value.TryGetProperty("fields", out var fields)
            || fields.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var definitions = new List<ConfigFieldDefinition>();
        var keys = new HashSet<string>(StringComparer.Ordinal);

        foreach (var field in fields.EnumerateArray())
        {
            if (field.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException("Setiap field config harus berupa object.");

            var key = ReadRequiredString(field, "key", "Key config wajib diisi.");
            var label = ReadRequiredString(field, "label", $"Label untuk config '{key}' wajib diisi.");
            var type = ReadRequiredString(field, "type", $"Type untuk config '{key}' wajib diisi.").ToLowerInvariant();

            if (!ConfigKeyRegex.IsMatch(key))
                throw new InvalidOperationException(
                    "Key config harus diawali huruf dan hanya berisi huruf, angka, atau underscore.");
            if (!keys.Add(key))
                throw new InvalidOperationException($"Key config '{key}' duplikat.");
            if (!SupportedConfigFieldTypes.Contains(type))
                throw new InvalidOperationException($"Type untuk config '{key}' tidak valid.");

            if (!field.TryGetProperty("required", out var requiredElement)
                || requiredElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                throw new InvalidOperationException($"Required untuk config '{key}' harus boolean.");
            }

            var required = requiredElement.GetBoolean();

            var options = new List<string>();
            if (field.TryGetProperty("options", out var optionsElement)
                && optionsElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var option in optionsElement.EnumerateArray())
                {
                    if (option.ValueKind == JsonValueKind.String)
                    {
                        var optionValue = option.GetString()?.Trim();
                        if (!string.IsNullOrWhiteSpace(optionValue))
                            options.Add(optionValue);
                    }
                }
            }

            if (type == "select" && options.Count == 0)
                throw new InvalidOperationException($"Options untuk config '{key}' wajib diisi.");

            definitions.Add(new ConfigFieldDefinition
            {
                Key = key,
                Label = label,
                Type = type,
                Required = required,
                DefaultValue = field.TryGetProperty("defaultValue", out var defaultValue)
                    ? defaultValue.Clone()
                    : null,
                Options = options
            });
        }

        return definitions;
    }

    private static string ReadRequiredString(JsonElement source, string propertyName, string errorMessage)
    {
        if (!source.TryGetProperty(propertyName, out var value)
            || value.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(value.GetString()))
        {
            throw new InvalidOperationException(errorMessage);
        }

        return value.GetString()!.Trim();
    }

    private static bool IsEmpty(JsonElement value)
    {
        return value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
               || (value.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(value.GetString()));
    }

    private static object SerializeContentData(JsonElement? contentData)
    {
        return contentData.HasValue
            ? JsonSerializer.Serialize(contentData.Value)
            : DBNull.Value;
    }

    private sealed class SectionDefinitionContract
    {
        public string SectionCode { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public JsonElement? ConfigSchema { get; set; }
        public bool IsActive { get; set; }
    }

    private sealed class ConfigFieldDefinition
    {
        public string Key { get; set; } = string.Empty;
        public string Label { get; set; } = string.Empty;
        public string Type { get; set; } = "text";
        public bool Required { get; set; }
        public JsonElement? DefaultValue { get; set; }
        public List<string> Options { get; set; } = [];
    }
}
