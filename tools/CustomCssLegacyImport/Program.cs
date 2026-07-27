using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ExCSS;
using Microsoft.Extensions.Configuration;
using MySqlConnector;
using skpd_multi_tenant_api.Services;

const int ExpectedSettingId = 4;
const int ExpectedSkpdId = 32;
const int ExpectedSourceBytes = 83;
const string ExpectedDomain = "bapperida.merauke.go.id";
const string ExpectedHash = "d2efb3ae4006b9ecf7b70e187827b79de4462fe79c88d5fea437eb82a4e6a008";

var apply = args.Contains("--apply", StringComparer.Ordinal);
if (args.Any(arg => arg != "--apply"))
{
    Console.Error.WriteLine("Usage: dotnet run --project tools/CustomCssLegacyImport [--apply]");
    return 2;
}

var environment = FindSetting("CUSTOM_CSS_IMPORT_ENVIRONMENT")
    ?? FindSetting("ASPNETCORE_ENVIRONMENT")
    ?? "Development";
if (environment.Equals("Production", StringComparison.OrdinalIgnoreCase))
{
    Console.Error.WriteLine("IMPORT_ABORT code=production_not_allowed");
    return 3;
}
if (!environment.Equals("Development", StringComparison.OrdinalIgnoreCase) &&
    !environment.Equals("QA", StringComparison.OrdinalIgnoreCase))
{
    Console.Error.WriteLine("IMPORT_ABORT code=environment_not_allowed");
    return 3;
}
if (apply && !string.Equals(FindSetting("ALLOW_CUSTOM_CSS_LEGACY_IMPORT"), "true", StringComparison.OrdinalIgnoreCase))
{
    Console.Error.WriteLine("IMPORT_ABORT code=explicit_apply_guard_required");
    return 3;
}

var connectionString = FindConnectionString();
var connectionBuilder = new MySqlConnectionStringBuilder(connectionString);
var allowedDatabases = (FindSetting("CUSTOM_CSS_IMPORT_ALLOWED_DATABASES") ?? string.Empty)
    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
if (!allowedDatabases.Contains(connectionBuilder.Database, StringComparer.OrdinalIgnoreCase))
{
    Console.Error.WriteLine("IMPORT_ABORT code=database_not_allowlisted");
    return 3;
}
QaDatabaseMutationAuthorization? qaAuthorization = null;
if (apply)
{
    qaAuthorization = QaDatabaseMutationGuard.Authorize(
        environment,
        connectionString,
        FindSetting("ALLOW_QA_DATABASE_MUTATION"),
        FindSetting("QA_DATABASE_ALLOWED_HOSTS"),
        FindSetting("QA_DATABASE_ALLOWED_NAMES"));
    Console.WriteLine($"QA database guard: allowed label={qaAuthorization.SafeDatabaseLabel}");
}

var configuration = new ConfigurationBuilder()
    .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:MySql"] = connectionString })
    .Build();
var factory = new MySqlConnectionFactory(configuration);
var validator = new CustomCssValidationService();

await using var readConnection = await factory.CreateOpenConnectionAsync();
var legacy = await ReadLegacyAsync(readConnection, forUpdate: false, null);
if (legacy is null)
{
    Console.Error.WriteLine("IMPORT_ABORT code=target_not_found");
    return 4;
}

var preconditionError = CheckPreconditions(legacy);
if (preconditionError is not null)
{
    Console.Error.WriteLine($"IMPORT_ABORT code={preconditionError}");
    return 4;
}

var importantRanges = FindImportantTokens(legacy.SourceCss);
if (importantRanges.Count != 1 || CountImportantDeclarations(legacy.SourceCss) != 1)
{
    Console.Error.WriteLine("IMPORT_ABORT code=important_count_changed");
    return 4;
}

var range = importantRanges[0];
var remediated = legacy.SourceCss.Remove(range.Start, range.Length);
if (!OnlyExpectedTokenChanged(legacy.SourceCss, remediated, range))
{
    Console.Error.WriteLine("IMPORT_ABORT code=remediation_not_minimal");
    return 4;
}

var beforeFingerprint = Fingerprint(legacy.SourceCss);
var afterFingerprint = Fingerprint(remediated);
if (!string.Equals(beforeFingerprint, afterFingerprint, StringComparison.Ordinal))
{
    Console.Error.WriteLine("IMPORT_ABORT code=semantic_content_changed");
    return 4;
}

var validation = validator.ValidateAndCompile(remediated);
if (!validation.Valid || validation.CompiledCss is null || validation.CssHash is null)
{
    Console.Error.WriteLine("IMPORT_ABORT code=validator_failed categories=" +
        string.Join(',', validation.Errors.Select(error => error.Code).Distinct()));
    return 4;
}

var deterministic = validator.ValidateAndCompile(remediated);
if (!deterministic.Valid || deterministic.CompiledCss != validation.CompiledCss || deterministic.CssHash != validation.CssHash)
{
    Console.Error.WriteLine("IMPORT_ABORT code=compiled_output_not_deterministic");
    return 4;
}

Console.WriteLine(JsonSerializer.Serialize(new
{
    mode = apply ? "apply" : "dry-run",
    target = new { settingId = ExpectedSettingId, skpdId = ExpectedSkpdId, domain = ExpectedDomain },
    originalHash = ExpectedHash,
    originalSourceBytes = ExpectedSourceBytes,
    remediation = "removed_important",
    importantTokens = 1,
    remediatedSourceBytes = validation.Summary.SourceBytes,
    compiledBytes = validation.Summary.CompiledBytes,
    validation.Summary.RuleCount,
    validation.Summary.SelectorCount,
    validation.Summary.DeclarationCount,
    validation.Summary.MaxNestingDepth,
    compiledHash = validation.CssHash,
    valid = true,
    database = qaAuthorization?.SafeDatabaseLabel ?? QaDatabaseMutationGuard.CreateSafeLabel(connectionString)
}));

if (!apply) return 0;
if (!await SchemaReadyAsync(readConnection))
{
    Console.Error.WriteLine("IMPORT_ABORT code=schema_not_ready");
    return 5;
}

await using var applyConnection = await factory.CreateOpenConnectionAsync();
await using var transaction = await applyConnection.BeginTransactionAsync();
try
{
    var locked = await ReadLegacyAsync(applyConnection, forUpdate: true, transaction);
    if (locked is null || CheckPreconditions(locked) is not null || locked.CustomCssVersion != 0 || locked.CustomCssHash is not null)
        throw new InvalidOperationException("source_changed_since_inventory");

    var lockedRanges = FindImportantTokens(locked.SourceCss);
    if (lockedRanges.Count != 1) throw new InvalidOperationException("important_count_changed");
    var lockedRemediated = locked.SourceCss.Remove(lockedRanges[0].Start, lockedRanges[0].Length);
    if (lockedRemediated != remediated) throw new InvalidOperationException("source_changed_since_inventory");

    var summaryJson = JsonSerializer.Serialize(new
    {
        importType = "legacy_remediation",
        originalHash = ExpectedHash,
        remediation = "removed_important",
        validation.Summary.SourceBytes,
        validation.Summary.CompiledBytes,
        validation.Summary.RuleCount,
        validation.Summary.SelectorCount,
        validation.Summary.DeclarationCount,
        validation.Summary.MaxNestingDepth,
        validation.Summary.Warnings
    });

    long revisionId;
    await using (var insert = applyConnection.CreateCommand())
    {
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT INTO skpd_template_css_revisions
                (skpd_id, skpd_template_id, version, source_css, compiled_css, css_hash,
                 validation_summary, status, created_by, published_at)
            VALUES
                (@skpdId, @settingId, 1, @sourceCss, @compiledCss, @hash,
                 @summary, 'published', NULL, UTC_TIMESTAMP());
            SELECT LAST_INSERT_ID();
            """;
        insert.Parameters.AddWithValue("@skpdId", ExpectedSkpdId);
        insert.Parameters.AddWithValue("@settingId", ExpectedSettingId);
        insert.Parameters.AddWithValue("@sourceCss", remediated);
        insert.Parameters.AddWithValue("@compiledCss", validation.CompiledCss);
        insert.Parameters.AddWithValue("@hash", validation.CssHash);
        insert.Parameters.AddWithValue("@summary", summaryJson);
        revisionId = Convert.ToInt64(await insert.ExecuteScalarAsync());
    }

    await using (var update = applyConnection.CreateCommand())
    {
        update.Transaction = transaction;
        update.CommandText = """
            UPDATE skpd_templates
            SET custom_css = @compiledCss,
                custom_css_hash = @hash,
                custom_css_version = 1,
                custom_css_updated_at = UTC_TIMESTAMP(),
                updated_at = UTC_TIMESTAMP()
            WHERE id = @settingId AND skpd_id = @skpdId
            """;
        update.Parameters.AddWithValue("@compiledCss", validation.CompiledCss);
        update.Parameters.AddWithValue("@hash", validation.CssHash);
        update.Parameters.AddWithValue("@settingId", ExpectedSettingId);
        update.Parameters.AddWithValue("@skpdId", ExpectedSkpdId);
        if (await update.ExecuteNonQueryAsync() != 1) throw new InvalidOperationException("active_update_failed");
    }

    await using (var audit = applyConnection.CreateCommand())
    {
        audit.Transaction = transaction;
        audit.CommandText = """
            INSERT INTO audit_logs
                (user_id, skpd_id, action, event_type, status, reason, identity,
                 entity_type, entity_id, new_data, ip_address, user_agent, created_at)
            VALUES
                (NULL, @skpdId, 'CUSTOM_CSS_LEGACY_IMPORT', 'custom_css.legacy_imported',
                 'success', 'removed_important', 'custom-css-import-tool',
                 'skpd_template_css_revisions', @revisionId, @metadata,
                 'local', 'CustomCssLegacyImport', UTC_TIMESTAMP())
            """;
        audit.Parameters.AddWithValue("@skpdId", ExpectedSkpdId);
        audit.Parameters.AddWithValue("@revisionId", revisionId);
        audit.Parameters.AddWithValue("@metadata", JsonSerializer.Serialize(new
        {
            revisionId,
            version = 1,
            cssHash = validation.CssHash,
            originalHash = ExpectedHash,
            remediation = "removed_important",
            validation.Summary.SourceBytes,
            validation.Summary.CompiledBytes,
            validation.Summary.RuleCount,
            validation.Summary.SelectorCount,
            validation.Summary.DeclarationCount
        }));
        await audit.ExecuteNonQueryAsync();
    }

    await transaction.CommitAsync();
    Console.WriteLine(JsonSerializer.Serialize(new { applied = true, revisionId, version = 1, compiledHash = validation.CssHash }));
    return 0;
}
catch (Exception ex)
{
    await transaction.RollbackAsync();
    Console.Error.WriteLine($"IMPORT_ABORT code={ex.Message}");
    return 6;
}

static string? CheckPreconditions(LegacyRow row)
{
    if (row.Id != ExpectedSettingId || row.SkpdId != ExpectedSkpdId || !row.Domain.Equals(ExpectedDomain, StringComparison.OrdinalIgnoreCase))
        return "target_identity_changed";
    if (Encoding.UTF8.GetByteCount(row.SourceCss) != ExpectedSourceBytes)
        return "source_size_changed_since_inventory";
    return Hash(row.SourceCss) == ExpectedHash ? null : "source_changed_since_inventory";
}

static async Task<LegacyRow?> ReadLegacyAsync(MySqlConnection connection, bool forUpdate, MySqlTransaction? transaction)
{
    await using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = """
        SELECT st.id, st.skpd_id, s.domain, st.custom_css,
               COALESCE(st.custom_css_version, 0) AS custom_css_version,
               st.custom_css_hash
        FROM skpd_templates st
        INNER JOIN skpd s ON s.id = st.skpd_id
        WHERE st.id = @id AND st.skpd_id = @skpdId AND s.domain = @domain
        LIMIT 1
        """ + (forUpdate ? " FOR UPDATE" : string.Empty);
    command.Parameters.AddWithValue("@id", ExpectedSettingId);
    command.Parameters.AddWithValue("@skpdId", ExpectedSkpdId);
    command.Parameters.AddWithValue("@domain", ExpectedDomain);
    try
    {
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) return null;
        return new LegacyRow(
            reader.GetInt32("id"),
            reader.GetInt32("skpd_id"),
            reader.GetString("domain"),
            reader.GetString("custom_css"),
            reader.GetInt32("custom_css_version"),
            reader.IsDBNull(reader.GetOrdinal("custom_css_hash")) ? null : reader.GetString("custom_css_hash"));
    }
    catch (MySqlException ex) when (ex.Number == 1054 && !forUpdate)
    {
        command.CommandText = """
            SELECT st.id, st.skpd_id, s.domain, st.custom_css
            FROM skpd_templates st
            INNER JOIN skpd s ON s.id = st.skpd_id
            WHERE st.id = @id AND st.skpd_id = @skpdId AND s.domain = @domain
            LIMIT 1
            """;
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) return null;
        return new LegacyRow(reader.GetInt32("id"), reader.GetInt32("skpd_id"), reader.GetString("domain"), reader.GetString("custom_css"), 0, null);
    }
}

static async Task<bool> SchemaReadyAsync(MySqlConnection connection)
{
    await using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT
          (SELECT COUNT(*) FROM information_schema.columns
           WHERE table_schema = DATABASE() AND table_name = 'skpd_templates'
             AND column_name IN ('custom_css_hash','custom_css_version','custom_css_updated_at')) = 3
          AND EXISTS (SELECT 1 FROM information_schema.tables
                      WHERE table_schema = DATABASE() AND table_name = 'skpd_template_css_revisions')
          AND EXISTS (SELECT 1 FROM permissions WHERE name = 'manage_custom_css')
        """;
    return Convert.ToBoolean(await command.ExecuteScalarAsync());
}

static List<(int Start, int Length)> FindImportantTokens(string source)
{
    var matches = new List<(int Start, int Length)>();
    var comment = false;
    char quote = '\0';
    for (var i = 0; i < source.Length; i++)
    {
        var current = source[i];
        var next = i + 1 < source.Length ? source[i + 1] : '\0';
        if (comment) { if (current == '*' && next == '/') { comment = false; i++; } continue; }
        if (quote != '\0') { if (current == '\\') i++; else if (current == quote) quote = '\0'; continue; }
        if (current == '/' && next == '*') { comment = true; i++; continue; }
        if (current is '\'' or '"') { quote = current; continue; }
        if (current != '!') continue;
        var end = i + 1;
        while (end < source.Length && char.IsWhiteSpace(source[end])) end++;
        const string keyword = "important";
        if (end + keyword.Length <= source.Length && source.AsSpan(end, keyword.Length).Equals(keyword, StringComparison.OrdinalIgnoreCase))
        {
            var after = end + keyword.Length;
            if (after == source.Length || !char.IsLetterOrDigit(source[after])) matches.Add((i, after - i));
        }
    }
    return matches;
}

static int CountImportantDeclarations(string source)
{
    var parser = new StylesheetParser(includeUnknownRules: true, includeUnknownDeclarations: true, preserveDuplicateProperties: true);
    var sheet = parser.Parse(source);
    return Flatten(sheet.Children.OfType<IRule>()).OfType<IStyleRule>().SelectMany(rule => rule.Style).Count(property => property.IsImportant);
}

static string Fingerprint(string source)
{
    var parser = new StylesheetParser(includeUnknownRules: true, includeUnknownDeclarations: true, preserveDuplicateProperties: true);
    var sheet = parser.Parse(source);
    var values = Flatten(sheet.Children.OfType<IRule>()).OfType<IStyleRule>()
        .SelectMany(rule => rule.Style.Select(property => $"{rule.SelectorText}|{property.Name}|{property.Value}"));
    return string.Join("\n", values);
}

static IEnumerable<IRule> Flatten(IEnumerable<IRule> rules)
{
    foreach (var rule in rules)
    {
        yield return rule;
        if (rule is IGroupingRule grouping)
            foreach (var child in Flatten(grouping.Rules)) yield return child;
    }
}

static bool OnlyExpectedTokenChanged(string original, string remediated, (int Start, int Length) range) =>
    remediated == original[..range.Start] + original[(range.Start + range.Length)..];

static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

static string FindConnectionString()
{
    var value = FindSetting("ConnectionStrings__MySql");
    return string.IsNullOrWhiteSpace(value)
        ? throw new InvalidOperationException("Connection string tidak ditemukan.")
        : value;
}

static string? FindSetting(string key)
{
    var environmentValue = Environment.GetEnvironmentVariable(key);
    if (!string.IsNullOrWhiteSpace(environmentValue)) return environmentValue;
    var path = Path.Combine(Directory.GetCurrentDirectory(), ".env.local");
    if (!File.Exists(path)) return null;
    var prefix = $"{key}=";
    var line = File.ReadLines(path).FirstOrDefault(item => item.StartsWith(prefix, StringComparison.Ordinal));
    return line?[prefix.Length..];
}

file sealed record LegacyRow(int Id, int SkpdId, string Domain, string SourceCss, int CustomCssVersion, string? CustomCssHash);
