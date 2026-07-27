using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CustomCssPilotQa;
using Microsoft.IdentityModel.Tokens;
using MySqlConnector;
using skpd_multi_tenant_api.Services;

const string QaHost = "qa-render-contract.merauke.go.id";

var settings = ReadEnvFile(Path.Combine(Directory.GetCurrentDirectory(), ".env.local"));
var environment = Setting(settings, "CUSTOM_CSS_PILOT_QA_ENVIRONMENT")
    ?? Setting(settings, "ASPNETCORE_ENVIRONMENT")
    ?? "Development";
if (environment.Equals("Production", StringComparison.OrdinalIgnoreCase) ||
    (!environment.Equals("Development", StringComparison.OrdinalIgnoreCase) &&
     !environment.Equals("QA", StringComparison.OrdinalIgnoreCase)))
{
    Console.Error.WriteLine("QA_ABORT code=environment_not_allowed");
    return 2;
}

var baseUrl = Environment.GetEnvironmentVariable("CUSTOM_CSS_PILOT_QA_API") ?? "https://localhost:7139/api/v1";
if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri) || !baseUri.IsLoopback)
{
    Console.Error.WriteLine("QA_ABORT code=local_api_required");
    return 2;
}

var connectionString = Required(settings, "ConnectionStrings__MySql");
var qaAuthorization = QaDatabaseMutationGuard.Authorize(
    environment,
    connectionString,
    Setting(settings, "ALLOW_QA_DATABASE_MUTATION"),
    Setting(settings, "QA_DATABASE_ALLOWED_HOSTS"),
    Setting(settings, "QA_DATABASE_ALLOWED_NAMES"));
Console.WriteLine($"QA database guard: allowed label={qaAuthorization.SafeDatabaseLabel}");
var issuer = Required(settings, "Jwt__Issuer");
var audience = Required(settings, "Jwt__Audience");
var secret = Required(settings, "Jwt__SecretKey");

await using var database = new MySqlConnection(connectionString);
await database.OpenAsync();
var snapshot = await LoadFixtureSnapshotAsync(database, QaHost);
var contract = new CustomCssRecurringQaContract(
    snapshot.SkpdId,
    snapshot.SettingId,
    snapshot.Domain,
    snapshot.CustomCssVersion,
    snapshot.CustomCssHash);
contract.EnsureDedicatedFixture(QaHost);
var crossTenantSkpdId = await ResolveCrossTenantSkpdIdAsync(database, snapshot.SkpdId);
var qaUserId = await ResolveQaUserIdAsync(database, snapshot.SkpdId);

using var handler = new HttpClientHandler
{
    ServerCertificateCustomValidationCallback = (request, _, _, errors) =>
        request.RequestUri?.IsLoopback == true || errors == System.Net.Security.SslPolicyErrors.None
};
using var http = new HttpClient(handler) { BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/") };

var templateToken = CreateToken(qaUserId, snapshot.SkpdId, ["manage_skpd_templates"], issuer, audience, secret);
var cssToken = CreateToken(qaUserId, snapshot.SkpdId, ["manage_custom_css"], issuer, audience, secret);
var superToken = CreateToken(qaUserId, null, ["manage_all"], issuer, audience, secret);

var checks = new List<object>();
var current = await GetJsonAsync(http, "skpd-templates/custom-css", cssToken);
Require(current["version"]?.GetValue<int>() == contract.BaselineVersion, "protected_baseline_version_mismatch");
Require(current["cssHash"]?.GetValue<string>() == contract.BaselineHash, "protected_baseline_hash_mismatch");
var revisions = await GetJsonAsync(http, "skpd-templates/custom-css/revisions", cssToken);
if (contract.BaselineVersion > 0)
{
    Require(revisions.AsArray().Any(item =>
        item?["version"]?.GetValue<int>() == contract.BaselineVersion &&
        item?["cssHash"]?.GetValue<string>() == contract.BaselineHash),
        "active_baseline_revision_missing");
}

var publicBaseline = await GetDataAsync(http, $"public/render-config?host={QaHost}");
Require(publicBaseline["theme"]?["customCssVersion"]?.GetValue<int>() == contract.BaselineVersion,
    "public_baseline_version_mismatch");
Require(publicBaseline["theme"]?["customCssHash"]?.GetValue<string>() == contract.BaselineHash,
    "public_baseline_hash_mismatch");
if (contract.BaselineVersion > 0) Require(SafePublicCss(publicBaseline), "public_baseline_css_invalid");
checks.Add(new { check = "relative_baseline", version = contract.BaselineVersion, pass = true });

var theme = await GetJsonAsync(http, "skpd-templates", templateToken);
var safeThemePayload = new JsonObject
{
    ["templateId"] = theme["templateId"]?.GetValue<int>() ?? 0,
    ["primaryColor"] = theme["primaryColor"]?.DeepClone(),
    ["secondaryColor"] = theme["secondaryColor"]?.DeepClone(),
    ["fontFamily"] = theme["fontFamily"]?.DeepClone(),
    ["headerStyle"] = theme["headerStyle"]?.DeepClone(),
    ["footerStyle"] = theme["footerStyle"]?.DeepClone(),
    ["heroLayout"] = theme["heroLayout"]?.DeepClone()
};
var safeTheme = await SendAsync(http, HttpMethod.Put, "skpd-templates/theme", safeThemePayload, templateToken);
Require(safeTheme.StatusCode == HttpStatusCode.OK, "safe_theme_update_failed");
var afterSafeTheme = await GetJsonAsync(http, "skpd-templates/custom-css", cssToken);
Require(afterSafeTheme["version"]?.GetValue<int>() == contract.BaselineVersion &&
        afterSafeTheme["cssHash"]?.GetValue<string>() == contract.BaselineHash,
    "safe_theme_changed_css");
checks.Add(new { check = "safe_theme_preserves_css", status = (int)safeTheme.StatusCode, pass = true });

var legacyPayload = (JsonObject)safeThemePayload.DeepClone();
legacyPayload["customCss"] = null;
var legacy = await SendAsync(http, HttpMethod.Put, "skpd-templates", legacyPayload, templateToken);
Require(legacy.StatusCode == HttpStatusCode.BadRequest && await ErrorCodeAsync(legacy) == "custom_css_separate_endpoint_required",
    "legacy_raw_css_contract_failed");
checks.Add(new { check = "legacy_custom_css_rejected", status = (int)legacy.StatusCode, pass = true });

var sourceA = CreateRunCss("header");
var sourceB = CreateRunCss("footer");
var validPayload = new JsonObject { ["sourceCss"] = sourceA };
var unauthorized = await SendAsync(http, HttpMethod.Post, "skpd-templates/custom-css/validate", validPayload, templateToken);
Require(unauthorized.StatusCode == HttpStatusCode.Forbidden, "unauthorized_css_not_denied");
checks.Add(new { check = "template_permission_cannot_manage_css", status = (int)unauthorized.StatusCode, pass = true });

var crossPayload = new JsonObject { ["skpdId"] = crossTenantSkpdId, ["sourceCss"] = sourceA };
var crossTenant = await SendAsync(http, HttpMethod.Post, "skpd-templates/custom-css/validate", crossPayload, cssToken);
Require(crossTenant.StatusCode == HttpStatusCode.Forbidden, "cross_tenant_css_not_denied");
checks.Add(new { check = "custom_css_cross_tenant_denied", status = (int)crossTenant.StatusCode, pass = true });

var superPayload = new JsonObject { ["skpdId"] = snapshot.SkpdId, ["sourceCss"] = sourceA };
var superValidate = await SendAsync(http, HttpMethod.Post, "skpd-templates/custom-css/validate", superPayload, superToken);
Require(superValidate.StatusCode == HttpStatusCode.OK, "superadmin_validate_failed");
checks.Add(new { check = "manage_all_cross_tenant_policy", status = (int)superValidate.StatusCode, pass = true });

var invalidPayload = new JsonObject { ["sourceCss"] = ".header { color: red !important; }" };
var invalid = await SendAsync(http, HttpMethod.Post, "skpd-templates/custom-css/validate", invalidPayload, cssToken);
Require(invalid.StatusCode == HttpStatusCode.BadRequest, "invalid_css_not_rejected");
checks.Add(new { check = "important_rejected", status = (int)invalid.StatusCode, pass = true });

var createdRevisionIds = new List<long>();
var createdVersions = new List<int>();
var createdHashes = new List<string>();
var cleanupResult = "not-run";
try
{
    var validate = await SendAsync(http, HttpMethod.Post, "skpd-templates/custom-css/validate", validPayload, cssToken);
    Require(validate.StatusCode == HttpStatusCode.OK, "valid_css_validate_failed");

    var publish = await SendAsync(http, HttpMethod.Put, "skpd-templates/custom-css", validPayload, cssToken);
    Require(publish.StatusCode == HttpStatusCode.OK, "publish_n_plus_1_failed");
    var publishJson = await ReadJsonAsync(publish);
    var publishData = publishJson["data"] ?? throw new InvalidOperationException("publish_n_plus_1_data_missing");
    var versionA = publishData["version"]?.GetValue<int>() ?? -1;
    var revisionA = publishData["revisionId"]?.GetValue<long>() ?? 0;
    var hashA = publishData["cssHash"]?.GetValue<string>() ?? string.Empty;
    Require(versionA == contract.PublishVersion && revisionA > 0, "publish_version_not_n_plus_1");
    createdRevisionIds.Add(revisionA);
    createdVersions.Add(versionA);
    createdHashes.Add(hashA);

    var publicA = await GetDataAsync(http, $"public/render-config?host={QaHost}");
    Require(publicA["theme"]?["customCssVersion"]?.GetValue<int>() == contract.PublishVersion,
        "public_cache_not_invalidated_n_plus_1");
    Require(publicA["theme"]?["customCssHash"]?.GetValue<string>() == hashA && SafePublicCss(publicA),
        "public_n_plus_1_css_invalid");

    var payloadB = new JsonObject { ["sourceCss"] = sourceB };
    var secondPublish = await SendAsync(http, HttpMethod.Put, "skpd-templates/custom-css", payloadB, cssToken);
    Require(secondPublish.StatusCode == HttpStatusCode.OK, "publish_n_plus_2_failed");
    var secondJson = await ReadJsonAsync(secondPublish);
    var secondData = secondJson["data"] ?? throw new InvalidOperationException("publish_n_plus_2_data_missing");
    var versionB = secondData["version"]?.GetValue<int>() ?? -1;
    var revisionB = secondData["revisionId"]?.GetValue<long>() ?? 0;
    var hashB = secondData["cssHash"]?.GetValue<string>() ?? string.Empty;
    Require(versionB == contract.SecondPublishVersion && revisionB > 0, "publish_version_not_n_plus_2");
    createdRevisionIds.Add(revisionB);
    createdVersions.Add(versionB);
    createdHashes.Add(hashB);

    var publicB = await GetDataAsync(http, $"public/render-config?host={QaHost}");
    Require(publicB["theme"]?["customCssVersion"]?.GetValue<int>() == contract.SecondPublishVersion,
        "public_cache_not_invalidated_n_plus_2");
    Require(publicB["theme"]?["customCssHash"]?.GetValue<string>() == hashB && SafePublicCss(publicB),
        "public_n_plus_2_css_invalid");
    checks.Add(new { check = "publish_n_plus_1_n_plus_2_cache", status = 200, pass = true });
}
finally
{
    await RestoreFixtureAsync(database, snapshot, qaUserId);
    var invalidate = await SendAsync(http, HttpMethod.Put, "skpd-templates/theme", safeThemePayload, templateToken);
    Require(invalidate.StatusCode == HttpStatusCode.OK, "cleanup_cache_invalidation_failed");
    await RestoreFixtureTimestampAsync(database, snapshot);

    var restored = await GetJsonAsync(http, "skpd-templates/custom-css", cssToken);
    Require(restored["version"]?.GetValue<int>() == contract.BaselineVersion &&
            restored["cssHash"]?.GetValue<string>() == contract.BaselineHash,
        "cleanup_protected_state_mismatch");
    var restoredPublic = await GetDataAsync(http, $"public/render-config?host={QaHost}");
    Require(restoredPublic["theme"]?["customCssVersion"]?.GetValue<int>() == contract.BaselineVersion &&
            restoredPublic["theme"]?["customCssHash"]?.GetValue<string>() == contract.BaselineHash,
        "cleanup_public_state_mismatch");
    cleanupResult = "restored";
    Console.Error.WriteLine("QA_CLEANUP status=restored");
}

Console.WriteLine(JsonSerializer.Serialize(new
{
    pass = true,
    target = new { skpdId = snapshot.SkpdId, settingId = snapshot.SettingId, domain = snapshot.Domain },
    baseline = new { version = contract.BaselineVersion, hash = contract.BaselineHash },
    createdVersions,
    createdHashes,
    cleanup = cleanupResult,
    checks
}));
return 0;

static async Task<CustomCssFixtureSnapshot> LoadFixtureSnapshotAsync(
    MySqlConnection connection,
    string expectedDomain)
{
    await using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT st.id, st.skpd_id, s.domain, st.custom_css, st.custom_css_hash,
               st.custom_css_version, st.custom_css_updated_at, st.updated_at
        FROM skpd_templates st
        INNER JOIN skpd s ON s.id = st.skpd_id
        WHERE LOWER(TRIM(TRAILING '.' FROM s.domain)) = @domain
          AND s.is_active = 1
          AND s.deleted_at IS NULL
        ORDER BY st.id
        LIMIT 2
        """;
    command.Parameters.AddWithValue("@domain", expectedDomain);

    var rows = new List<CustomCssFixtureSnapshot>();
    await using (var reader = await command.ExecuteReaderAsync())
    {
        while (await reader.ReadAsync())
        {
            rows.Add(new CustomCssFixtureSnapshot(
                reader.GetInt32("id"),
                reader.GetInt32("skpd_id"),
                reader.GetString("domain").TrimEnd('.').ToLowerInvariant(),
                reader.IsDBNull(reader.GetOrdinal("custom_css")) ? null : reader.GetString("custom_css"),
                reader.IsDBNull(reader.GetOrdinal("custom_css_hash")) ? null : reader.GetString("custom_css_hash"),
                reader.GetInt32("custom_css_version"),
                reader.IsDBNull(reader.GetOrdinal("custom_css_updated_at")) ? null : reader.GetDateTime("custom_css_updated_at"),
                reader.IsDBNull(reader.GetOrdinal("updated_at")) ? null : reader.GetDateTime("updated_at"),
                []));
        }
    }

    if (rows.Count != 1)
        throw new InvalidOperationException(rows.Count == 0
            ? "qa_fixture_not_found"
            : "qa_fixture_not_unique");

    var snapshot = rows[0];
    await using var revisions = connection.CreateCommand();
    revisions.CommandText = """
        SELECT id
        FROM skpd_template_css_revisions
        WHERE skpd_id = @skpdId AND skpd_template_id = @settingId
        """;
    revisions.Parameters.AddWithValue("@skpdId", snapshot.SkpdId);
    revisions.Parameters.AddWithValue("@settingId", snapshot.SettingId);
    await using var revisionReader = await revisions.ExecuteReaderAsync();
    while (await revisionReader.ReadAsync()) snapshot.RevisionIds.Add(revisionReader.GetInt64("id"));
    return snapshot;
}

static async Task<int> ResolveCrossTenantSkpdIdAsync(MySqlConnection connection, int qaSkpdId)
{
    await using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT id
        FROM skpd
        WHERE id <> @qaSkpdId AND is_active = 1 AND deleted_at IS NULL
        ORDER BY id
        LIMIT 1
        """;
    command.Parameters.AddWithValue("@qaSkpdId", qaSkpdId);
    return Convert.ToInt32(await command.ExecuteScalarAsync()
        ?? throw new InvalidOperationException("cross_tenant_fixture_missing"));
}

static async Task<long> ResolveQaUserIdAsync(MySqlConnection connection, int qaSkpdId)
{
    await using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT id
        FROM users
        WHERE skpd_id = @qaSkpdId AND is_active = 1 AND deleted_at IS NULL
        ORDER BY id
        LIMIT 1
        """;
    command.Parameters.AddWithValue("@qaSkpdId", qaSkpdId);
    return Convert.ToInt64(await command.ExecuteScalarAsync()
        ?? throw new InvalidOperationException("qa_fixture_user_missing"));
}

static async Task RestoreFixtureAsync(
    MySqlConnection connection,
    CustomCssFixtureSnapshot snapshot,
    long qaUserId)
{
    await using var transaction = await connection.BeginTransactionAsync();
    try
    {
        int currentVersion;
        await using (var read = connection.CreateCommand())
        {
            read.Transaction = transaction;
            read.CommandText = """
                SELECT custom_css_version
                FROM skpd_templates
                WHERE id = @settingId AND skpd_id = @skpdId
                LIMIT 1 FOR UPDATE
                """;
            read.Parameters.AddWithValue("@settingId", snapshot.SettingId);
            read.Parameters.AddWithValue("@skpdId", snapshot.SkpdId);
            currentVersion = Convert.ToInt32(await read.ExecuteScalarAsync()
                ?? throw new InvalidOperationException("cleanup_fixture_missing"));
        }

        var newRevisions = new List<(long Id, int Version, long? CreatedBy)>();
        await using (var revisions = connection.CreateCommand())
        {
            revisions.Transaction = transaction;
            revisions.CommandText = """
                SELECT id, version, created_by
                FROM skpd_template_css_revisions
                WHERE skpd_id = @skpdId AND skpd_template_id = @settingId
                ORDER BY version
                FOR UPDATE
                """;
            revisions.Parameters.AddWithValue("@skpdId", snapshot.SkpdId);
            revisions.Parameters.AddWithValue("@settingId", snapshot.SettingId);
            await using var reader = await revisions.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var id = reader.GetInt64("id");
                if (!snapshot.RevisionIds.Contains(id))
                {
                    newRevisions.Add((
                        id,
                        reader.GetInt32("version"),
                        reader.IsDBNull(reader.GetOrdinal("created_by")) ? null : reader.GetInt64("created_by")));
                }
            }
        }

        if (newRevisions.Count > 2 || newRevisions.Any(item => item.CreatedBy != qaUserId))
            throw new InvalidOperationException("cleanup_unowned_revision_detected");
        for (var index = 0; index < newRevisions.Count; index++)
        {
            if (newRevisions[index].Version != snapshot.CustomCssVersion + index + 1)
                throw new InvalidOperationException("cleanup_revision_sequence_mismatch");
        }

        var expectedVersion = checked(snapshot.CustomCssVersion + newRevisions.Count);
        if (currentVersion != expectedVersion)
            throw new InvalidOperationException("cleanup_concurrent_custom_css_change");

        if (newRevisions.Count > 0)
        {
            await using var delete = connection.CreateCommand();
            delete.Transaction = transaction;
            var parameterNames = new List<string>();
            for (var index = 0; index < newRevisions.Count; index++)
            {
                var name = $"@revision{index}";
                parameterNames.Add(name);
                delete.Parameters.AddWithValue(name, newRevisions[index].Id);
            }
            delete.CommandText = $"""
                DELETE FROM skpd_template_css_revisions
                WHERE skpd_id = @skpdId
                  AND skpd_template_id = @settingId
                  AND id IN ({string.Join(", ", parameterNames)})
                """;
            delete.Parameters.AddWithValue("@skpdId", snapshot.SkpdId);
            delete.Parameters.AddWithValue("@settingId", snapshot.SettingId);
            if (await delete.ExecuteNonQueryAsync() != newRevisions.Count)
                throw new InvalidOperationException("cleanup_revision_count_mismatch");
        }

        await using (var restore = connection.CreateCommand())
        {
            restore.Transaction = transaction;
            restore.CommandText = """
                UPDATE skpd_templates
                SET custom_css = @customCss,
                    custom_css_hash = @customCssHash,
                    custom_css_version = @customCssVersion,
                    custom_css_updated_at = @customCssUpdatedAt,
                    updated_at = @updatedAt
                WHERE id = @settingId AND skpd_id = @skpdId
                """;
            restore.Parameters.AddWithValue("@customCss", (object?)snapshot.CustomCss ?? DBNull.Value);
            restore.Parameters.AddWithValue("@customCssHash", (object?)snapshot.CustomCssHash ?? DBNull.Value);
            restore.Parameters.AddWithValue("@customCssVersion", snapshot.CustomCssVersion);
            restore.Parameters.AddWithValue("@customCssUpdatedAt", (object?)snapshot.CustomCssUpdatedAt ?? DBNull.Value);
            restore.Parameters.AddWithValue("@updatedAt", (object?)snapshot.UpdatedAt ?? DBNull.Value);
            restore.Parameters.AddWithValue("@settingId", snapshot.SettingId);
            restore.Parameters.AddWithValue("@skpdId", snapshot.SkpdId);
            if (await restore.ExecuteNonQueryAsync() != 1)
                throw new InvalidOperationException("cleanup_restore_failed");
        }

        await transaction.CommitAsync();
    }
    catch
    {
        await transaction.RollbackAsync();
        throw;
    }
}

static async Task RestoreFixtureTimestampAsync(
    MySqlConnection connection,
    CustomCssFixtureSnapshot snapshot)
{
    await using var command = connection.CreateCommand();
    command.CommandText = """
        UPDATE skpd_templates
        SET updated_at = @updatedAt
        WHERE id = @settingId AND skpd_id = @skpdId
          AND custom_css_version = @customCssVersion
          AND (custom_css_hash <=> @customCssHash)
        """;
    command.Parameters.AddWithValue("@updatedAt", (object?)snapshot.UpdatedAt ?? DBNull.Value);
    command.Parameters.AddWithValue("@settingId", snapshot.SettingId);
    command.Parameters.AddWithValue("@skpdId", snapshot.SkpdId);
    command.Parameters.AddWithValue("@customCssVersion", snapshot.CustomCssVersion);
    command.Parameters.AddWithValue("@customCssHash", (object?)snapshot.CustomCssHash ?? DBNull.Value);
    if (await command.ExecuteNonQueryAsync() != 1)
        throw new InvalidOperationException("cleanup_timestamp_restore_failed");
}

static string CreateRunCss(string selector)
{
    var color = Convert.ToHexString(RandomNumberGenerator.GetBytes(3)).ToLowerInvariant();
    return $".{selector} {{ color: #{color}; }}";
}

static async Task<HttpResponseMessage> SendAsync(HttpClient http, HttpMethod method, string path, JsonNode body, string token)
{
    using var request = new HttpRequestMessage(method, path)
    {
        Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
    };
    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
    return await http.SendAsync(request);
}

static async Task<JsonNode> GetJsonAsync(HttpClient http, string path, string token)
{
    using var request = new HttpRequestMessage(HttpMethod.Get, path);
    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
    using var response = await http.SendAsync(request);
    Require(response.StatusCode == HttpStatusCode.OK, $"get_failed_{path}_{(int)response.StatusCode}");
    return await ReadJsonAsync(response);
}

static async Task<JsonNode> GetDataAsync(HttpClient http, string path)
{
    using var response = await http.GetAsync(path);
    Require(response.StatusCode == HttpStatusCode.OK, $"public_get_failed_{(int)response.StatusCode}");
    return (await ReadJsonAsync(response))["data"] ?? throw new InvalidOperationException("public_data_missing");
}

static async Task<JsonNode> ReadJsonAsync(HttpResponseMessage response) =>
    JsonNode.Parse(await response.Content.ReadAsStringAsync()) ?? throw new InvalidOperationException("json_missing");

static async Task<string?> ErrorCodeAsync(HttpResponseMessage response) =>
    (await ReadJsonAsync(response))["code"]?.GetValue<string>();

static bool SafePublicCss(JsonNode data)
{
    var css = data["theme"]?["customCss"]?.GetValue<string>();
    return !string.IsNullOrWhiteSpace(css) && css.Contains("[data-tenant-public-root]", StringComparison.Ordinal) &&
        !css.Contains("!important", StringComparison.OrdinalIgnoreCase) && !css.Contains("url(", StringComparison.OrdinalIgnoreCase) &&
        !css.Contains("@import", StringComparison.OrdinalIgnoreCase) && !css.Contains('<') && !css.Contains('>');
}

static string CreateToken(long userId, int? skpdId, string[] permissions, string issuer, string audience, string secret)
{
    var claims = new List<Claim>
    {
        new(ClaimTypes.NameIdentifier, userId.ToString()),
        new(ClaimTypes.Name, "custom_css_pilot_qa")
    };
    if (skpdId.HasValue) claims.Add(new Claim("skpd_id", skpdId.Value.ToString()));
    claims.AddRange(permissions.Select(permission => new Claim("permission", permission)));
    var credentials = new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secret)), SecurityAlgorithms.HmacSha256);
    return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
        issuer, audience, claims, DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddMinutes(10), credentials));
}

static Dictionary<string, string> ReadEnvFile(string path) => File.ReadLines(path)
    .Where(line => !string.IsNullOrWhiteSpace(line) && !line.TrimStart().StartsWith('#') && line.Contains('='))
    .Select(line => line.Split('=', 2))
    .ToDictionary(parts => parts[0], parts => parts[1], StringComparer.OrdinalIgnoreCase);

static string Required(Dictionary<string, string> values, string key) =>
    Setting(values, key) is { } value && !string.IsNullOrWhiteSpace(value)
        ? value
        : throw new InvalidOperationException($"missing_{key}");

static string? Setting(Dictionary<string, string> values, string key) =>
    Environment.GetEnvironmentVariable(key)
    ?? (values.TryGetValue(key, out var value) ? value : null);

static void Require(bool condition, string code)
{
    if (!condition) throw new InvalidOperationException(code);
}

file sealed record CustomCssFixtureSnapshot(
    int SettingId,
    int SkpdId,
    string Domain,
    string? CustomCss,
    string? CustomCssHash,
    int CustomCssVersion,
    DateTime? CustomCssUpdatedAt,
    DateTime? UpdatedAt,
    HashSet<long> RevisionIds);
