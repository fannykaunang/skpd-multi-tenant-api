using System.Data;
using MySqlConnector;
using skpd_multi_tenant_api.Models;

namespace skpd_multi_tenant_api.Services;

public interface ITemplateSectionService
{
    Task<IReadOnlyList<TemplateSection>> GetAllByTemplateIdAsync(int templateId, CancellationToken ct = default);
    Task<IReadOnlyList<TemplateSection>?> GetPublicByTenantTemplateAsync(
        int skpdId,
        int? requestedTemplateId,
        CancellationToken ct = default);
    Task<TemplateSection?> GetByIdAsync(int id, CancellationToken ct = default);
    Task<TemplateSection> CreateAsync(CreateTemplateSectionRequest request, CancellationToken ct = default);
    Task<bool> UpdateAsync(int id, UpdateTemplateSectionRequest request, CancellationToken ct = default);
    Task<bool> DeleteAsync(int id, CancellationToken ct = default);
    Task ReorderAsync(int templateId, int[] orderedIds, CancellationToken ct = default);
}

public sealed class TemplateSectionService(IMySqlConnectionFactory connectionFactory) : ITemplateSectionService
{
    public async Task<IReadOnlyList<TemplateSection>> GetAllByTemplateIdAsync(int templateId, CancellationToken ct = default)
    {
        var items = new List<TemplateSection>();
        await using var conn = await connectionFactory.CreateOpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT ts.id, ts.template_id, ts.section_code, ts.default_order,
                   sd.id AS section_definition_id,
                   sd.display_name, sd.renderer_key, sd.data_source_key,
                   sd.is_active AS is_definition_active
            FROM template_sections ts
            LEFT JOIN section_definitions sd ON sd.section_code = ts.section_code
            WHERE ts.template_id = @templateId
            ORDER BY ts.default_order ASC, ts.id ASC";
        cmd.Parameters.AddWithValue("@templateId", templateId);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            items.Add(MapSection(reader));

        return items;
    }

    public async Task<IReadOnlyList<TemplateSection>?> GetPublicByTenantTemplateAsync(
        int skpdId,
        int? requestedTemplateId,
        CancellationToken ct = default)
    {
        await using var conn = await connectionFactory.CreateOpenConnectionAsync(ct);
        int activeTemplateId;
        await using (var templateCmd = conn.CreateCommand())
        {
            templateCmd.CommandText = @"
                SELECT st.template_id
                FROM skpd_templates st
                INNER JOIN templates t
                    ON t.id = st.template_id
                   AND t.is_active = 1
                WHERE st.skpd_id = @skpdId
                LIMIT 1";
            templateCmd.Parameters.AddWithValue("@skpdId", skpdId);

            var rawTemplateId = await templateCmd.ExecuteScalarAsync(ct);
            if (rawTemplateId is null or DBNull)
                return null;

            activeTemplateId = Convert.ToInt32(rawTemplateId);
        }

        if (requestedTemplateId.HasValue && requestedTemplateId.Value != activeTemplateId)
            return null;

        var items = new List<TemplateSection>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT ts.id, ts.template_id, ts.section_code, ts.default_order,
                   sd.id AS section_definition_id,
                   sd.display_name, sd.renderer_key, sd.data_source_key,
                   sd.is_active AS is_definition_active
            FROM template_sections ts
            INNER JOIN section_definitions sd
                ON sd.section_code = ts.section_code
               AND sd.is_active = 1
            WHERE ts.template_id = @templateId
            ORDER BY ts.default_order ASC, ts.id ASC";
        cmd.Parameters.AddWithValue("@templateId", activeTemplateId);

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

    public async Task<TemplateSection?> GetByIdAsync(int id, CancellationToken ct = default)
    {
        await using var conn = await connectionFactory.CreateOpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT ts.id, ts.template_id, ts.section_code, ts.default_order,
                   sd.id AS section_definition_id,
                   sd.display_name, sd.renderer_key, sd.data_source_key,
                   sd.is_active AS is_definition_active
            FROM template_sections ts
            LEFT JOIN section_definitions sd ON sd.section_code = ts.section_code
            WHERE ts.id = @id
            LIMIT 1";
        cmd.Parameters.AddWithValue("@id", id);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? MapSection(reader) : null;
    }

    public async Task<TemplateSection> CreateAsync(CreateTemplateSectionRequest request, CancellationToken ct = default)
    {
        await using var conn = await connectionFactory.CreateOpenConnectionAsync(ct);
        var sectionCode = request.SectionCode.Trim();
        ValidateDefaultOrder(request.DefaultOrder);
        await EnsureTemplateExistsAsync(conn, request.TemplateId, ct);
        await ValidateActiveSectionDefinitionAsync(conn, sectionCode, ct);
        await EnsureTemplateSectionIsUniqueAsync(conn, request.TemplateId, sectionCode, exceptId: null, ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO template_sections (template_id, section_code, default_order)
            VALUES (@templateId, @sectionCode, @defaultOrder);
            SELECT LAST_INSERT_ID();";
        cmd.Parameters.AddWithValue("@templateId", request.TemplateId);
        cmd.Parameters.AddWithValue("@sectionCode", sectionCode);
        cmd.Parameters.AddWithValue("@defaultOrder", request.DefaultOrder);

        int newId;
        try
        {
            newId = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
        }
        catch (MySqlException ex) when (ex.Number == 1062)
        {
            throw new InvalidOperationException(
                $"Section '{sectionCode}' sudah ada pada template ini.");
        }

        return await GetByIdAsync(newId, ct)
            ?? throw new InvalidOperationException("Gagal mengambil data section setelah insert.");
    }

    public async Task<bool> UpdateAsync(int id, UpdateTemplateSectionRequest request, CancellationToken ct = default)
    {
        await using var conn = await connectionFactory.CreateOpenConnectionAsync(ct);
        var sectionCode = request.SectionCode.Trim();
        ValidateDefaultOrder(request.DefaultOrder);
        await ValidateActiveSectionDefinitionAsync(conn, sectionCode, ct);
        await EnsureTemplateSectionIsUniqueAsync(conn, await GetTemplateIdAsync(conn, id, ct), sectionCode, id, ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            UPDATE template_sections
            SET section_code = @sectionCode,
                default_order = @defaultOrder
            WHERE id = @id";
        cmd.Parameters.AddWithValue("@id", id);
        cmd.Parameters.AddWithValue("@sectionCode", sectionCode);
        cmd.Parameters.AddWithValue("@defaultOrder", request.DefaultOrder);

        try
        {
            return await cmd.ExecuteNonQueryAsync(ct) > 0;
        }
        catch (MySqlException ex) when (ex.Number == 1062)
        {
            throw new InvalidOperationException(
                $"Section '{sectionCode}' sudah ada pada template ini.");
        }
    }

    public async Task<bool> DeleteAsync(int id, CancellationToken ct = default)
    {
        await using var conn = await connectionFactory.CreateOpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM template_sections WHERE id = @id";
        cmd.Parameters.AddWithValue("@id", id);

        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    public async Task ReorderAsync(int templateId, int[] orderedIds, CancellationToken ct = default)
    {
        await using var conn = await connectionFactory.CreateOpenConnectionAsync(ct);
        for (var i = 0; i < orderedIds.Length; i++)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                UPDATE template_sections
                SET default_order = @order
                WHERE id = @id AND template_id = @templateId";
            cmd.Parameters.AddWithValue("@order", i + 1);
            cmd.Parameters.AddWithValue("@id", orderedIds[i]);
            cmd.Parameters.AddWithValue("@templateId", templateId);
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }

    private static TemplateSection MapSection(System.Data.Common.DbDataReader reader)
    {
        var hasSectionDefinition = !reader.IsDBNull(reader.GetOrdinal("section_definition_id"));

        return new TemplateSection
        {
            Id = reader.GetInt32("id"),
            TemplateId = reader.GetInt32("template_id"),
            SectionCode = reader.IsDBNull(reader.GetOrdinal("section_code"))
                ? string.Empty
                : reader.GetString("section_code"),
            DefaultOrder = reader.IsDBNull(reader.GetOrdinal("default_order"))
                ? 0
                : reader.GetInt32("default_order"),
            DisplayName = reader.IsDBNull(reader.GetOrdinal("display_name"))
                ? null
                : reader.GetString("display_name"),
            RendererKey = reader.IsDBNull(reader.GetOrdinal("renderer_key"))
                ? null
                : reader.GetString("renderer_key"),
            DataSourceKey = reader.IsDBNull(reader.GetOrdinal("data_source_key"))
                ? null
                : reader.GetString("data_source_key"),
            HasSectionDefinition = hasSectionDefinition,
            IsDefinitionActive = reader.IsDBNull(reader.GetOrdinal("is_definition_active"))
                ? null
                : reader.GetBoolean("is_definition_active"),
        };
    }

    private static async Task ValidateActiveSectionDefinitionAsync(
        MySqlConnection conn,
        string sectionCode,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sectionCode))
            throw new InvalidOperationException("sectionCode wajib diisi.");

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT is_active
            FROM section_definitions
            WHERE section_code = @sectionCode
            LIMIT 1";
        cmd.Parameters.AddWithValue("@sectionCode", sectionCode);

        var rawValue = await cmd.ExecuteScalarAsync(ct);
        if (rawValue is null or DBNull)
            throw new InvalidOperationException($"Definisi section '{sectionCode}' tidak ditemukan.");

        if (!Convert.ToBoolean(rawValue))
            throw new InvalidOperationException($"Definisi section '{sectionCode}' tidak aktif.");
    }

    private static async Task EnsureTemplateExistsAsync(
        MySqlConnection conn,
        int templateId,
        CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM templates WHERE id = @templateId";
        cmd.Parameters.AddWithValue("@templateId", templateId);

        var count = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
        if (count == 0)
            throw new InvalidOperationException("Template tidak ditemukan.");
    }

    private static async Task<int> GetTemplateIdAsync(
        MySqlConnection conn,
        int id,
        CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT template_id FROM template_sections WHERE id = @id LIMIT 1";
        cmd.Parameters.AddWithValue("@id", id);

        var rawValue = await cmd.ExecuteScalarAsync(ct);
        if (rawValue is null or DBNull)
            throw new InvalidOperationException("Section tidak ditemukan.");

        return Convert.ToInt32(rawValue);
    }

    private static async Task EnsureTemplateSectionIsUniqueAsync(
        MySqlConnection conn,
        int templateId,
        string sectionCode,
        int? exceptId,
        CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = exceptId.HasValue
            ? @"
              SELECT COUNT(*)
              FROM template_sections
              WHERE template_id = @templateId
                AND section_code = @sectionCode
                AND id <> @exceptId"
            : @"
              SELECT COUNT(*)
              FROM template_sections
              WHERE template_id = @templateId
                AND section_code = @sectionCode";
        cmd.Parameters.AddWithValue("@templateId", templateId);
        cmd.Parameters.AddWithValue("@sectionCode", sectionCode);
        if (exceptId.HasValue)
            cmd.Parameters.AddWithValue("@exceptId", exceptId.Value);

        var count = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
        if (count > 0)
            throw new InvalidOperationException($"Section '{sectionCode}' sudah ada pada template ini.");
    }

    private static void ValidateDefaultOrder(int defaultOrder)
    {
        if (defaultOrder <= 0)
            throw new InvalidOperationException("defaultOrder harus lebih besar dari 0.");
    }
}
