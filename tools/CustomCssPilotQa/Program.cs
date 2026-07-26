using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.IdentityModel.Tokens;

const int PilotSkpdId = 32;
const int CrossTenantSkpdId = 31;
const string PilotHost = "bapperida.merauke.go.id";
const string Version1Hash = "d1aa8374df620e31ecddfa76014cee129b81635971fc3522290806d87739cc43";
const string Version2Source = ".header { background-color: #7d6608; }\n.footer { font-size: 1rem; }";

var environment = Environment.GetEnvironmentVariable("CUSTOM_CSS_PILOT_QA_ENVIRONMENT")
    ?? Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT")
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

var settings = ReadEnvFile(Path.Combine(Directory.GetCurrentDirectory(), ".env.local"));
var issuer = Required(settings, "Jwt__Issuer");
var audience = Required(settings, "Jwt__Audience");
var secret = Required(settings, "Jwt__SecretKey");

using var handler = new HttpClientHandler
{
    ServerCertificateCustomValidationCallback = (request, _, _, errors) =>
        request.RequestUri?.IsLoopback == true || errors == System.Net.Security.SslPolicyErrors.None
};
using var http = new HttpClient(handler) { BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/") };

var templateToken = CreateToken(PilotSkpdId, ["manage_skpd_templates"], issuer, audience, secret);
var cssToken = CreateToken(PilotSkpdId, ["manage_custom_css"], issuer, audience, secret);
var superToken = CreateToken(null, ["manage_all"], issuer, audience, secret);

var checks = new List<object>();
var publicV1 = await GetDataAsync(http, $"public/render-config?host={PilotHost}");
Require(publicV1["theme"]?["customCssVersion"]?.GetValue<int>() == 1, "pilot_version_1_required");
Require(publicV1["theme"]?["customCssHash"]?.GetValue<string>() == Version1Hash, "pilot_hash_1_required");
Require(SafePublicCss(publicV1), "pilot_public_css_invalid");

var current = await GetJsonAsync(http, "skpd-templates/custom-css", cssToken);
Require(current["version"]?.GetValue<int>() == 1, "protected_current_version_1_required");
var revisions = await GetJsonAsync(http, "skpd-templates/custom-css/revisions", cssToken);
var revision1Id = revisions.AsArray()
    .Single(item => item?["version"]?.GetValue<int>() == 1)?["id"]?.GetValue<long>()
    ?? throw new InvalidOperationException("revision_1_not_found");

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
Require(afterSafeTheme["version"]?.GetValue<int>() == 1 && afterSafeTheme["cssHash"]?.GetValue<string>() == Version1Hash,
    "safe_theme_changed_css");
checks.Add(new { check = "safe_theme_preserves_css", status = (int)safeTheme.StatusCode, pass = true });

var legacyPayload = (JsonObject)safeThemePayload.DeepClone();
legacyPayload["customCss"] = null;
var legacy = await SendAsync(http, HttpMethod.Put, "skpd-templates", legacyPayload, templateToken);
Require(legacy.StatusCode == HttpStatusCode.BadRequest && await ErrorCodeAsync(legacy) == "custom_css_separate_endpoint_required",
    "legacy_raw_css_contract_failed");
checks.Add(new { check = "legacy_custom_css_rejected", status = (int)legacy.StatusCode, pass = true });

var validPayload = new JsonObject { ["sourceCss"] = Version2Source };
var unauthorized = await SendAsync(http, HttpMethod.Post, "skpd-templates/custom-css/validate", validPayload, templateToken);
Require(unauthorized.StatusCode == HttpStatusCode.Forbidden, "unauthorized_css_not_denied");
checks.Add(new { check = "template_permission_cannot_manage_css", status = (int)unauthorized.StatusCode, pass = true });

var crossPayload = new JsonObject { ["skpdId"] = CrossTenantSkpdId, ["sourceCss"] = Version2Source };
var crossTenant = await SendAsync(http, HttpMethod.Post, "skpd-templates/custom-css/validate", crossPayload, cssToken);
Require(crossTenant.StatusCode == HttpStatusCode.Forbidden, "cross_tenant_css_not_denied");
checks.Add(new { check = "custom_css_cross_tenant_denied", status = (int)crossTenant.StatusCode, pass = true });

var superPayload = new JsonObject { ["skpdId"] = PilotSkpdId, ["sourceCss"] = Version2Source };
var superValidate = await SendAsync(http, HttpMethod.Post, "skpd-templates/custom-css/validate", superPayload, superToken);
Require(superValidate.StatusCode == HttpStatusCode.OK, "superadmin_validate_failed");
checks.Add(new { check = "manage_all_cross_tenant_policy", status = (int)superValidate.StatusCode, pass = true });

var invalidPayload = new JsonObject { ["sourceCss"] = ".header { color: red !important; }" };
var invalid = await SendAsync(http, HttpMethod.Post, "skpd-templates/custom-css/validate", invalidPayload, cssToken);
Require(invalid.StatusCode == HttpStatusCode.BadRequest, "invalid_css_not_rejected");
checks.Add(new { check = "important_rejected", status = (int)invalid.StatusCode, pass = true });

var publishV2Done = false;
var rollbackDone = false;
try
{
    var validate = await SendAsync(http, HttpMethod.Post, "skpd-templates/custom-css/validate", validPayload, cssToken);
    Require(validate.StatusCode == HttpStatusCode.OK, "valid_css_validate_failed");

    var publish = await SendAsync(http, HttpMethod.Put, "skpd-templates/custom-css", validPayload, cssToken);
    Require(publish.StatusCode == HttpStatusCode.OK, "publish_v2_failed");
    var publishJson = await ReadJsonAsync(publish);
    Require(publishJson["data"]?["version"]?.GetValue<int>() == 2, "publish_version_not_2");
    publishV2Done = true;

    var publicV2 = await GetDataAsync(http, $"public/render-config?host={PilotHost}");
    Require(publicV2["theme"]?["customCssVersion"]?.GetValue<int>() == 2, "public_cache_not_invalidated_v2");
    Require(SafePublicCss(publicV2), "public_v2_css_invalid");

    var rollback = await SendAsync(http, HttpMethod.Post, $"skpd-templates/custom-css/rollback/{revision1Id}",
        new JsonObject { ["sourceCss"] = "" }, cssToken);
    Require(rollback.StatusCode == HttpStatusCode.OK, "rollback_v3_failed");
    var rollbackJson = await ReadJsonAsync(rollback);
    Require(rollbackJson["data"]?["version"]?.GetValue<int>() == 3, "rollback_version_not_3");
    Require(rollbackJson["data"]?["cssHash"]?.GetValue<string>() == Version1Hash, "rollback_hash_not_v1");
    rollbackDone = true;

    var publicV3 = await GetDataAsync(http, $"public/render-config?host={PilotHost}");
    Require(publicV3["theme"]?["customCssVersion"]?.GetValue<int>() == 3, "public_cache_not_invalidated_v3");
    Require(publicV3["theme"]?["customCssHash"]?.GetValue<string>() == Version1Hash, "public_v3_hash_not_v1");
    Require(SafePublicCss(publicV3), "public_v3_css_invalid");
    checks.Add(new { check = "publish_v2_rollback_v3_cache", status = 200, pass = true });
}
finally
{
    if (publishV2Done && !rollbackDone)
    {
        var cleanup = await SendAsync(http, HttpMethod.Post, $"skpd-templates/custom-css/rollback/{revision1Id}",
            new JsonObject { ["sourceCss"] = "" }, cssToken);
        Console.Error.WriteLine($"QA_CLEANUP rollback_status={(int)cleanup.StatusCode}");
    }
}

Console.WriteLine(JsonSerializer.Serialize(new
{
    pass = true,
    target = new { skpdId = PilotSkpdId, domain = PilotHost },
    finalVersion = 3,
    finalHash = Version1Hash,
    checks
}));
return 0;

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

static string CreateToken(int? skpdId, string[] permissions, string issuer, string audience, string secret)
{
    var claims = new List<Claim>
    {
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
    values.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
        ? value
        : throw new InvalidOperationException($"missing_{key}");

static void Require(bool condition, string code)
{
    if (!condition) throw new InvalidOperationException(code);
}
