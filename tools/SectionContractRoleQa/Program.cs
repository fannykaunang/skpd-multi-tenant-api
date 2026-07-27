using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MySqlConnector;
using skpd_multi_tenant_api.Services;

var options = QaOptions.Parse(args);
var envValues = LoadEnvFile(options.EnvFile);
var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__MySql")
    ?? GetEnvValue(envValues, "ConnectionStrings__MySql")
    ?? throw new InvalidOperationException("ConnectionStrings__MySql tidak ditemukan.");
var otpHashKey = Environment.GetEnvironmentVariable("Otp__HashKey")
    ?? GetEnvValue(envValues, "Otp__HashKey")
    ?? throw new InvalidOperationException("Otp__HashKey tidak ditemukan.");
var qaAuthorization = QaDatabaseMutationGuard.Authorize(
    Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT")
        ?? GetEnvValue(envValues, "ASPNETCORE_ENVIRONMENT")
        ?? "Development",
    connectionString,
    Environment.GetEnvironmentVariable("ALLOW_QA_DATABASE_MUTATION")
        ?? GetEnvValue(envValues, "ALLOW_QA_DATABASE_MUTATION"),
    Environment.GetEnvironmentVariable("QA_DATABASE_ALLOWED_HOSTS")
        ?? GetEnvValue(envValues, "QA_DATABASE_ALLOWED_HOSTS"),
    Environment.GetEnvironmentVariable("QA_DATABASE_ALLOWED_NAMES")
        ?? GetEnvValue(envValues, "QA_DATABASE_ALLOWED_NAMES"));
Console.WriteLine($"QA database guard: allowed label={qaAuthorization.SafeDatabaseLabel}");

var roleCases = new[]
{
    new RoleCase(
        Key: "manage_skpd_sections only",
        RoleName: "QA_SectionContract_ManageSkpdSectionsOnly",
        Username: "qa_section_contract_sections",
        Email: "qa.section-contract.sections@local.test",
        Permission: "manage_skpd_sections",
        ExpectedMenu: new MenuExpectation(
            HeroSkpd: true,
            SectionSkpd: true,
            SectionDefinitions: true,
            SkpdSections: true,
            TemplateSections: false),
        ExpectedApi: new ApiExpectation(
            SectionDefinitions: HttpStatusCode.OK,
            SkpdSections: HttpStatusCode.OK,
            TemplateSections: HttpStatusCode.Forbidden,
            SkpdHeroSettings: HttpStatusCode.OK)),
    new RoleCase(
        Key: "manage_templates only",
        RoleName: "QA_SectionContract_ManageTemplatesOnly",
        Username: "qa_section_contract_templates",
        Email: "qa.section-contract.templates@local.test",
        Permission: "manage_templates",
        ExpectedMenu: new MenuExpectation(
            HeroSkpd: false,
            SectionSkpd: true,
            SectionDefinitions: true,
            SkpdSections: false,
            TemplateSections: true),
        ExpectedApi: new ApiExpectation(
            SectionDefinitions: HttpStatusCode.OK,
            SkpdSections: HttpStatusCode.Forbidden,
            TemplateSections: HttpStatusCode.OK,
            SkpdHeroSettings: HttpStatusCode.Forbidden)),
    new RoleCase(
        Key: "manage_skpd_hero_settings only",
        RoleName: "QA_SectionContract_ManageSkpdHeroOnly",
        Username: "qa_section_contract_hero",
        Email: "qa.section-contract.hero@local.test",
        Permission: "manage_skpd_hero_settings",
        ExpectedMenu: new MenuExpectation(
            HeroSkpd: true,
            SectionSkpd: false,
            SectionDefinitions: false,
            SkpdSections: false,
            TemplateSections: false),
        ExpectedApi: new ApiExpectation(
            SectionDefinitions: HttpStatusCode.Forbidden,
            SkpdSections: HttpStatusCode.Forbidden,
            TemplateSections: HttpStatusCode.Forbidden,
            SkpdHeroSettings: HttpStatusCode.OK)),
};

await using var connection = new MySqlConnection(connectionString);
await connection.OpenAsync();

var seededAccounts = new List<SeededAccount>();
var shouldRunRoleQa = !options.PublicRenderSmoke
                      || options.BrowserSmoke
                      || !string.IsNullOrWhiteSpace(options.BrowserSeedsPath);
int? skpdId = null;
int? templateId = null;

if (shouldRunRoleQa)
{
    skpdId = options.SkpdId ?? await GetFirstActiveSkpdIdAsync(connection);
    templateId = options.TemplateId ?? await GetFirstTemplateIdAsync(connection);

    foreach (var roleCase in roleCases)
    {
        seededAccounts.Add(await SeedRoleAndUserAsync(connection, roleCase, skpdId.Value));
    }
}

if (!string.IsNullOrWhiteSpace(options.BrowserSeedsPath) && !options.BrowserSmoke)
{
    await WriteBrowserSeedsAsync(
        options.BrowserSeedsPath,
        await CreateBrowserSeedsAsync(connection, seededAccounts, otpHashKey));
    Console.WriteLine($"Browser seeds: {options.BrowserSeedsPath}");
    return 0;
}

var results = new List<RoleQaResult>();
if (shouldRunRoleQa)
{
    foreach (var account in seededAccounts)
    {
        results.Add(await RunRoleCaseAsync(
            connection,
            account,
            options.ApiBaseUrl,
            options.FrontendBaseUrl,
            templateId!.Value,
            otpHashKey));
    }

    var report = BuildReport(results, options.ApiBaseUrl, skpdId!.Value, templateId!.Value);
    Directory.CreateDirectory(Path.GetDirectoryName(options.ReportPath)!);
    await File.WriteAllTextAsync(options.ReportPath, report, Encoding.UTF8);

    Console.WriteLine(report);
    Console.WriteLine();
    Console.WriteLine($"Report: {options.ReportPath}");
}

BrowserSmokeReport? browserReport = null;
if (options.BrowserSmoke)
{
    var browserSeeds = await CreateBrowserSeedsAsync(connection, seededAccounts, otpHashKey);
    if (!string.IsNullOrWhiteSpace(options.BrowserSeedsPath))
    {
        await WriteBrowserSeedsAsync(options.BrowserSeedsPath, browserSeeds);
        Console.WriteLine($"Browser seeds: {options.BrowserSeedsPath}");
    }

    browserReport = await BrowserSmokeRunner.RunAsync(
        browserSeeds,
        new BrowserSmokeOptions(
            FrontendBaseUrl: options.FrontendBaseUrl,
            ApiBaseUrl: options.ApiBaseUrl,
            ReportPath: options.BrowserReportPath,
            JsonReportPath: options.BrowserJsonPath,
            ScreenshotDir: options.BrowserScreenshotDir,
            ChromePath: options.ChromePath,
            ChromeDebugPort: options.ChromeDebugPort,
            KeepBrowser: options.KeepBrowser),
        (email, ct) => SeedOtpAsync(connection, email, otpHashKey));

    Console.WriteLine();
    Console.WriteLine($"Browser smoke report: {options.BrowserReportPath}");
    Console.WriteLine($"Browser smoke JSON: {options.BrowserJsonPath}");
    Console.WriteLine($"Browser smoke screenshots: {options.BrowserScreenshotDir}");
    Console.WriteLine($"Browser smoke result: {PassFail(browserReport.Pass)}");
}

PublicRenderConfigQaReport? publicRenderReport = null;
if (options.PublicRenderSmoke)
{
    publicRenderReport = await PublicRenderConfigQaRunner.RunAsync(
        connection,
        new PublicRenderConfigQaOptions(
            ApiBaseUrl: options.ApiBaseUrl,
            FrontendBaseUrl: options.FrontendBaseUrl,
            PublicHost: options.PublicRenderHost,
            ReportPath: options.PublicRenderReportPath,
            JsonReportPath: options.PublicRenderJsonPath,
            ScreenshotDir: options.PublicRenderScreenshotDir,
            FrontendRoot: options.FrontendRoot,
            OtpHashKey: otpHashKey,
            ChromePath: options.ChromePath,
            ChromeDebugPort: options.ChromeDebugPort,
            KeepBrowser: options.KeepBrowser));

    Console.WriteLine();
    Console.WriteLine($"Public render-config report: {options.PublicRenderReportPath}");
    Console.WriteLine($"Public render-config JSON: {options.PublicRenderJsonPath}");
    Console.WriteLine($"Public render-config screenshots: {options.PublicRenderScreenshotDir}");
    Console.WriteLine($"Public render-config result: {PassFail(publicRenderReport.Pass)}");
}

var failed = results.SelectMany(r => r.Checks).Any(c => !c.Pass)
    || results.Any(r => !r.PermissionsAfterRefresh.Contains(r.RoleCase.Permission))
    || (browserReport is not null && !browserReport.Pass)
    || (publicRenderReport is not null && !publicRenderReport.Pass);
return failed ? 1 : 0;

static async Task<List<BrowserSeed>> CreateBrowserSeedsAsync(
    MySqlConnection connection,
    IReadOnlyList<SeededAccount> seededAccounts,
    string otpHashKey)
{
    var browserSeeds = new List<BrowserSeed>();
    foreach (var account in seededAccounts)
    {
        browserSeeds.Add(new BrowserSeed(
            account.RoleCase.Key,
            account.Username,
            account.Email,
            account.Password,
            string.Empty,
            account.RoleCase.ExpectedMenu,
            account.RoleCase.ExpectedApi));
    }

    return browserSeeds;
}

static async Task WriteBrowserSeedsAsync(string path, IReadOnlyList<BrowserSeed> browserSeeds)
{
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    await File.WriteAllTextAsync(
        path,
        JsonSerializer.Serialize(browserSeeds, new JsonSerializerOptions { WriteIndented = true }),
        Encoding.UTF8);
}

static async Task<RoleQaResult> RunRoleCaseAsync(
    MySqlConnection connection,
    SeededAccount account,
    string apiBaseUrl,
    string frontendBaseUrl,
    int templateId,
    string otpHashKey)
{
    var handler = new HttpClientHandler
    {
        CookieContainer = new CookieContainer(),
        UseCookies = true,
    };
    using var client = new HttpClient(handler)
    {
        BaseAddress = new Uri(EnsureTrailingSlash(apiBaseUrl)),
    };

    var otp = await SeedOtpAsync(connection, account.Email, otpHashKey);
    var verifyResponse = await client.PostAsync(
        "auth/verify-otp",
        JsonBody(new { usernameOrEmail = account.Email, code = otp }));
    await EnsureSuccessAsync(verifyResponse, "auth/verify-otp");
    await ConfigureBrowserCsrfAsync(client, frontendBaseUrl);

    var permissionsAfterLogin = await GetMePermissionsAsync(client);

    var refreshResponse = await client.PostAsync("auth/refresh", JsonBody(new { }));
    await EnsureSuccessAsync(refreshResponse, "auth/refresh");
    var permissionsAfterRefresh = await GetMePermissionsAsync(client);

    var checks = new List<CheckResult>
    {
        await ExpectStatusAsync(
            client,
            account.RoleCase.Key,
            "GET /section-definitions",
            HttpMethod.Get,
            "section-definitions",
            account.RoleCase.ExpectedApi.SectionDefinitions),
        await ExpectStatusAsync(
            client,
            account.RoleCase.Key,
            "GET /skpd-sections",
            HttpMethod.Get,
            "skpd-sections",
            account.RoleCase.ExpectedApi.SkpdSections),
        await ExpectStatusAsync(
            client,
            account.RoleCase.Key,
            "GET /template-sections",
            HttpMethod.Get,
            $"template-sections?templateId={templateId}",
            account.RoleCase.ExpectedApi.TemplateSections),
        await ExpectStatusAsync(
            client,
            account.RoleCase.Key,
            "GET /skpd-hero-settings",
            HttpMethod.Get,
            "skpd-hero-settings",
            account.RoleCase.ExpectedApi.SkpdHeroSettings),
    };

    return new RoleQaResult(
        account.RoleCase,
        account.Username,
        permissionsAfterLogin,
        permissionsAfterRefresh,
        checks);
}

static async Task<CheckResult> ExpectStatusAsync(
    HttpClient client,
    string roleKey,
    string label,
    HttpMethod method,
    string path,
    HttpStatusCode expected)
{
    using var request = new HttpRequestMessage(method, path);
    using var response = await client.SendAsync(request);
    return new CheckResult(roleKey, label, expected, response.StatusCode);
}

static async Task<IReadOnlyList<string>> GetMePermissionsAsync(HttpClient client)
{
    using var response = await client.GetAsync("auth/me");
    await EnsureSuccessAsync(response, "auth/me");
    await using var stream = await response.Content.ReadAsStreamAsync();
    using var doc = await JsonDocument.ParseAsync(stream);

    return doc.RootElement
        .GetProperty("permissions")
        .EnumerateArray()
        .Select(item => item.GetString() ?? string.Empty)
        .Where(item => item.Length > 0)
        .OrderBy(item => item, StringComparer.OrdinalIgnoreCase)
        .ToArray();
}

static async Task ConfigureBrowserCsrfAsync(HttpClient client, string frontendBaseUrl)
{
    using var response = await client.GetAsync("auth/csrf");
    await EnsureSuccessAsync(response, "auth/csrf");
    await using var stream = await response.Content.ReadAsStreamAsync();
    using var document = await JsonDocument.ParseAsync(stream);
    var token = document.RootElement.GetProperty("token").GetString()
        ?? throw new InvalidOperationException("Token CSRF QA tidak tersedia.");
    client.DefaultRequestHeaders.Remove("Origin");
    client.DefaultRequestHeaders.Remove("X-CSRF-TOKEN");
    client.DefaultRequestHeaders.Add("Origin", ResolveHttpOrigin(frontendBaseUrl));
    client.DefaultRequestHeaders.Add("X-CSRF-TOKEN", token);
}

static string ResolveHttpOrigin(string value)
{
    if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
        || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        || !string.IsNullOrEmpty(uri.UserInfo))
    {
        throw new InvalidOperationException("--frontend-base harus berupa absolute HTTP(S) URL.");
    }

    return uri.GetLeftPart(UriPartial.Authority);
}

static async Task EnsureSuccessAsync(HttpResponseMessage response, string label)
{
    if (response.IsSuccessStatusCode) return;

    var body = await response.Content.ReadAsStringAsync();
    throw new InvalidOperationException($"{label} gagal: {(int)response.StatusCode} {response.StatusCode}. {body}");
}

static async Task<SeededAccount> SeedRoleAndUserAsync(
    MySqlConnection connection,
    RoleCase roleCase,
    int skpdId)
{
    await EnsurePermissionAsync(connection, roleCase.Permission, $"QA permission for {roleCase.Key}");
    var roleId = await EnsureRoleAsync(connection, skpdId, roleCase.RoleName, $"QA role: {roleCase.Key}");
    await SetRolePermissionAsync(connection, roleId, roleCase.Permission);

    var password = $"Qa!{Guid.NewGuid():N}a1";
    var passwordHash = BCrypt.Net.BCrypt.HashPassword(password, 12);
    var userId = await EnsureUserAsync(connection, skpdId, roleCase.Username, roleCase.Email, passwordHash);
    await SetUserRoleAsync(connection, userId, roleId);
    await RevokeRefreshTokensAsync(connection, userId);

    return new SeededAccount(roleCase, roleCase.Username, roleCase.Email, password, userId, roleId);
}

static async Task EnsurePermissionAsync(MySqlConnection connection, string name, string description)
{
    await using var cmd = connection.CreateCommand();
    cmd.CommandText = """
        INSERT INTO permissions (name, description)
        VALUES (@name, @description)
        ON DUPLICATE KEY UPDATE description = @description
        """;
    cmd.Parameters.AddWithValue("@name", name);
    cmd.Parameters.AddWithValue("@description", description);
    await cmd.ExecuteNonQueryAsync();
}

static async Task<int> EnsureRoleAsync(MySqlConnection connection, int skpdId, string name, string description)
{
    await using (var insert = connection.CreateCommand())
    {
        insert.CommandText = """
            INSERT INTO roles (skpd_id, name, description, created_at)
            SELECT @skpdId, @name, @description, UTC_TIMESTAMP()
            WHERE NOT EXISTS (
                SELECT 1 FROM roles WHERE skpd_id = @skpdId AND name = @name
            )
            """;
        insert.Parameters.AddWithValue("@skpdId", skpdId);
        insert.Parameters.AddWithValue("@name", name);
        insert.Parameters.AddWithValue("@description", description);
        await insert.ExecuteNonQueryAsync();
    }

    await using (var update = connection.CreateCommand())
    {
        update.CommandText = "UPDATE roles SET description = @description WHERE skpd_id = @skpdId AND name = @name";
        update.Parameters.AddWithValue("@skpdId", skpdId);
        update.Parameters.AddWithValue("@name", name);
        update.Parameters.AddWithValue("@description", description);
        await update.ExecuteNonQueryAsync();
    }

    await using var select = connection.CreateCommand();
    select.CommandText = "SELECT id FROM roles WHERE skpd_id = @skpdId AND name = @name LIMIT 1";
    select.Parameters.AddWithValue("@skpdId", skpdId);
    select.Parameters.AddWithValue("@name", name);
    return Convert.ToInt32(await select.ExecuteScalarAsync());
}

static async Task SetRolePermissionAsync(MySqlConnection connection, int roleId, string permissionName)
{
    await using (var delete = connection.CreateCommand())
    {
        delete.CommandText = "DELETE FROM role_permissions WHERE role_id = @roleId";
        delete.Parameters.AddWithValue("@roleId", roleId);
        await delete.ExecuteNonQueryAsync();
    }

    await using var insert = connection.CreateCommand();
    insert.CommandText = """
        INSERT INTO role_permissions (role_id, permission_id)
        SELECT @roleId, id FROM permissions WHERE name = @permissionName
        """;
    insert.Parameters.AddWithValue("@roleId", roleId);
    insert.Parameters.AddWithValue("@permissionName", permissionName);
    await insert.ExecuteNonQueryAsync();
}

static async Task<long> EnsureUserAsync(
    MySqlConnection connection,
    int skpdId,
    string username,
    string email,
    string passwordHash)
{
    await using var upsert = connection.CreateCommand();
    upsert.CommandText = """
        INSERT INTO users
            (skpd_id, username, email, password_hash, is_active, failed_login_attempt, lockout_until, last_failed_login, created_at, updated_at, deleted_at)
        VALUES
            (@skpdId, @username, @email, @passwordHash, 1, 0, NULL, NULL, UTC_TIMESTAMP(), UTC_TIMESTAMP(), NULL)
        ON DUPLICATE KEY UPDATE
            skpd_id = @skpdId,
            email = @email,
            password_hash = @passwordHash,
            is_active = 1,
            failed_login_attempt = 0,
            lockout_until = NULL,
            last_failed_login = NULL,
            deleted_at = NULL,
            updated_at = UTC_TIMESTAMP()
        """;
    upsert.Parameters.AddWithValue("@skpdId", skpdId);
    upsert.Parameters.AddWithValue("@username", username);
    upsert.Parameters.AddWithValue("@email", email);
    upsert.Parameters.AddWithValue("@passwordHash", passwordHash);
    await upsert.ExecuteNonQueryAsync();

    await using var select = connection.CreateCommand();
    select.CommandText = "SELECT id FROM users WHERE username = @username LIMIT 1";
    select.Parameters.AddWithValue("@username", username);
    return Convert.ToInt64(await select.ExecuteScalarAsync());
}

static async Task SetUserRoleAsync(MySqlConnection connection, long userId, int roleId)
{
    await using (var delete = connection.CreateCommand())
    {
        delete.CommandText = "DELETE FROM user_roles WHERE user_id = @userId";
        delete.Parameters.AddWithValue("@userId", userId);
        await delete.ExecuteNonQueryAsync();
    }

    await using var insert = connection.CreateCommand();
    insert.CommandText = "INSERT INTO user_roles (user_id, role_id) VALUES (@userId, @roleId)";
    insert.Parameters.AddWithValue("@userId", userId);
    insert.Parameters.AddWithValue("@roleId", roleId);
    await insert.ExecuteNonQueryAsync();
}

static async Task RevokeRefreshTokensAsync(MySqlConnection connection, long userId)
{
    await using var cmd = connection.CreateCommand();
    cmd.CommandText = "UPDATE refresh_tokens SET revoked = 1 WHERE user_id = @userId";
    cmd.Parameters.AddWithValue("@userId", userId);
    await cmd.ExecuteNonQueryAsync();
}

static async Task<string> SeedOtpAsync(MySqlConnection connection, string email, string otpHashKey)
{
    await using (var invalidate = connection.CreateCommand())
    {
        invalidate.CommandText = """
            UPDATE otp_codes
            SET is_used = 1
            WHERE email = @email AND type = 'login' AND is_used = 0
            """;
        invalidate.Parameters.AddWithValue("@email", email);
        await invalidate.ExecuteNonQueryAsync();
    }

    var code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
    await using var insert = connection.CreateCommand();
    insert.CommandText = """
        INSERT INTO otp_codes (email, code, type, expires_at, is_used, failed_attempts, created_at)
        VALUES (@email, @codeHash, 'login', UTC_TIMESTAMP() + INTERVAL 5 MINUTE, 0, 0, UTC_TIMESTAMP())
        """;
    insert.Parameters.AddWithValue("@email", email);
    insert.Parameters.AddWithValue("@codeHash", HashOtp(code, otpHashKey));
    await insert.ExecuteNonQueryAsync();
    return code;
}

static string HashOtp(string code, string otpHashKey)
{
    using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(otpHashKey));
    return $"hmac-sha256:{Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(code))).ToLowerInvariant()}";
}

static async Task<int> GetFirstActiveSkpdIdAsync(MySqlConnection connection)
{
    await using var cmd = connection.CreateCommand();
    cmd.CommandText = "SELECT id FROM skpd WHERE is_active = 1 ORDER BY id LIMIT 1";
    var value = await cmd.ExecuteScalarAsync();
    return value is null
        ? throw new InvalidOperationException("Tidak ada SKPD aktif untuk QA.")
        : Convert.ToInt32(value);
}

static async Task<int> GetFirstTemplateIdAsync(MySqlConnection connection)
{
    await using var cmd = connection.CreateCommand();
    cmd.CommandText = "SELECT id FROM templates ORDER BY id LIMIT 1";
    var value = await cmd.ExecuteScalarAsync();
    return value is null
        ? throw new InvalidOperationException("Tidak ada template untuk QA template_sections.")
        : Convert.ToInt32(value);
}

static string BuildReport(
    IReadOnlyList<RoleQaResult> results,
    string apiBaseUrl,
    int skpdId,
    int templateId)
{
    var sb = new StringBuilder();
    sb.AppendLine("# Section Contract Role QA Matrix");
    sb.AppendLine();
    sb.AppendLine($"Generated at: {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}");
    sb.AppendLine($"API base: `{apiBaseUrl}`");
    sb.AppendLine($"SKPD ID: `{skpdId}`");
    sb.AppendLine($"Template ID: `{templateId}`");
    sb.AppendLine();
    sb.AppendLine("Auth path: QA tool seeds one login OTP in `otp_codes`, then uses real `/auth/verify-otp`, `/auth/me`, and `/auth/refresh`. It does not call `/auth/login`, so SMTP delivery is not required.");
    sb.AppendLine();

    sb.AppendLine("## Live Permissions");
    sb.AppendLine();
    sb.AppendLine("| Role | User | Permission after login | Permission after refresh | Result |");
    sb.AppendLine("| --- | --- | --- | --- | --- |");
    foreach (var result in results)
    {
        var hasAfterLogin = result.PermissionsAfterLogin.Contains(result.RoleCase.Permission);
        var hasAfterRefresh = result.PermissionsAfterRefresh.Contains(result.RoleCase.Permission);
        sb.AppendLine(
            $"| {result.RoleCase.Key} | `{result.Username}` | {FormatPermissions(result.PermissionsAfterLogin)} | {FormatPermissions(result.PermissionsAfterRefresh)} | {PassFail(hasAfterLogin && hasAfterRefresh)} |");
    }

    sb.AppendLine();
    sb.AppendLine("## Menu And Dashboard Guard Expectation");
    sb.AppendLine();
    sb.AppendLine("| Role | Hero SKPD | Section SKPD | Definisi Section | SKPD Sections | Template Sections |");
    sb.AppendLine("| --- | --- | --- | --- | --- | --- |");
    foreach (var result in results)
    {
        var menu = result.RoleCase.ExpectedMenu;
        sb.AppendLine(
            $"| {result.RoleCase.Key} | {AllowBlock(menu.HeroSkpd)} | {AllowBlock(menu.SectionSkpd)} | {AllowBlock(menu.SectionDefinitions)} | {AllowBlock(menu.SkpdSections)} | {AllowBlock(menu.TemplateSections)} |");
    }

    sb.AppendLine();
    sb.AppendLine("## API Status Matrix After Refresh");
    sb.AppendLine();
    sb.AppendLine("| Role | Check | Expected | Actual | Result |");
    sb.AppendLine("| --- | --- | --- | --- | --- |");
    foreach (var check in results.SelectMany(r => r.Checks))
    {
        sb.AppendLine(
            $"| {check.RoleKey} | {check.Label} | {(int)check.Expected} {check.Expected} | {(int)check.Actual} {check.Actual} | {PassFail(check.Pass)} |");
    }

    return sb.ToString();
}

static string FormatPermissions(IReadOnlyList<string> permissions)
{
    return permissions.Count == 0
        ? "-"
        : string.Join(", ", permissions.Select(item => $"`{item}`"));
}

static string AllowBlock(bool value) => value ? "ALLOW" : "BLOCK";
static string PassFail(bool value) => value ? "PASS" : "FAIL";

static StringContent JsonBody<T>(T value)
{
    return new StringContent(
        JsonSerializer.Serialize(value),
        Encoding.UTF8,
        "application/json");
}

static Dictionary<string, string> LoadEnvFile(string path)
{
    var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    if (!File.Exists(path)) return values;

    foreach (var rawLine in File.ReadLines(path))
    {
        var line = rawLine.Trim();
        if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal)) continue;

        var equalsIndex = line.IndexOf('=');
        if (equalsIndex <= 0) continue;

        var key = line[..equalsIndex].Trim();
        var value = line[(equalsIndex + 1)..].Trim().Trim('"');
        values[key] = value;
    }

    return values;
}

static string? GetEnvValue(Dictionary<string, string> values, string key)
{
    return values.TryGetValue(key, out var value) ? value : null;
}

static string EnsureTrailingSlash(string value)
{
    return value.EndsWith("/", StringComparison.Ordinal) ? value : $"{value}/";
}

record QaOptions(
    string ApiBaseUrl,
    string FrontendBaseUrl,
    string EnvFile,
    string ReportPath,
    string? BrowserSeedsPath,
    bool BrowserSmoke,
    bool PublicRenderSmoke,
    string BrowserReportPath,
    string BrowserJsonPath,
    string BrowserScreenshotDir,
    string PublicRenderHost,
    string PublicRenderReportPath,
    string PublicRenderJsonPath,
    string PublicRenderScreenshotDir,
    string FrontendRoot,
    string? ChromePath,
    int ChromeDebugPort,
    bool KeepBrowser,
    int? SkpdId,
    int? TemplateId)
{
    public static QaOptions Parse(string[] args)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal)) continue;
            var key = args[i][2..];
            var value = i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal)
                ? args[++i]
                : "true";
            map[key] = value;
        }

        return new QaOptions(
            ApiBaseUrl: map.GetValueOrDefault("api-base", "http://localhost:5102/api/v1"),
            FrontendBaseUrl: map.GetValueOrDefault("frontend-base", "http://localhost:3005"),
            EnvFile: map.GetValueOrDefault("env-file", ".env.local"),
            ReportPath: map.GetValueOrDefault("report", Path.Combine("Docs", "qa", "section-contract-role-matrix.latest.md")),
            BrowserSeedsPath: map.GetValueOrDefault("browser-seeds"),
            BrowserSmoke: ParseBool(map.GetValueOrDefault("browser-smoke")),
            PublicRenderSmoke: ParseBool(map.GetValueOrDefault("public-render-smoke")),
            BrowserReportPath: map.GetValueOrDefault("browser-report", Path.Combine("Docs", "qa", "section-contract-browser-smoke.latest.md")),
            BrowserJsonPath: map.GetValueOrDefault("browser-json", Path.Combine("Docs", "qa", "section-contract-browser-smoke.latest.json")),
            BrowserScreenshotDir: map.GetValueOrDefault("browser-screenshot-dir", Path.Combine("Docs", "qa", "screenshots")),
            PublicRenderHost: map.GetValueOrDefault("public-host", "qa-render-contract.merauke.go.id"),
            PublicRenderReportPath: map.GetValueOrDefault("public-render-report", Path.Combine("Docs", "qa", "public-render-config-smoke.latest.md")),
            PublicRenderJsonPath: map.GetValueOrDefault("public-render-json", Path.Combine("Docs", "qa", "public-render-config-smoke.latest.json")),
            PublicRenderScreenshotDir: map.GetValueOrDefault("public-render-screenshot-dir", Path.Combine("Docs", "qa", "screenshots")),
            FrontendRoot: map.GetValueOrDefault("frontend-root", Path.Combine("..", "skpd-multi-tenant-web")),
            ChromePath: map.GetValueOrDefault("chrome-path"),
            ChromeDebugPort: map.TryGetValue("chrome-debug-port", out var chromeDebugPort) ? int.Parse(chromeDebugPort) : 0,
            KeepBrowser: ParseBool(map.GetValueOrDefault("keep-browser")),
            SkpdId: map.TryGetValue("skpd-id", out var skpdId) ? int.Parse(skpdId) : null,
            TemplateId: map.TryGetValue("template-id", out var templateId) ? int.Parse(templateId) : null);
    }

    private static bool ParseBool(string? value)
    {
        return value is not null
            && (value.Equals("true", StringComparison.OrdinalIgnoreCase)
                || value.Equals("1", StringComparison.OrdinalIgnoreCase)
                || value.Equals("yes", StringComparison.OrdinalIgnoreCase));
    }
}

record RoleCase(
    string Key,
    string RoleName,
    string Username,
    string Email,
    string Permission,
    MenuExpectation ExpectedMenu,
    ApiExpectation ExpectedApi);

record MenuExpectation(
    bool HeroSkpd,
    bool SectionSkpd,
    bool SectionDefinitions,
    bool SkpdSections,
    bool TemplateSections);

record ApiExpectation(
    HttpStatusCode SectionDefinitions,
    HttpStatusCode SkpdSections,
    HttpStatusCode TemplateSections,
    HttpStatusCode SkpdHeroSettings);

record SeededAccount(
    RoleCase RoleCase,
    string Username,
    string Email,
    string Password,
    long UserId,
    int RoleId);

record BrowserSeed(
    string Key,
    string Username,
    string Email,
    string Password,
    string Otp,
    MenuExpectation ExpectedMenu,
    ApiExpectation ExpectedApi);

record RoleQaResult(
    RoleCase RoleCase,
    string Username,
    IReadOnlyList<string> PermissionsAfterLogin,
    IReadOnlyList<string> PermissionsAfterRefresh,
    IReadOnlyList<CheckResult> Checks);

record CheckResult(
    string RoleKey,
    string Label,
    HttpStatusCode Expected,
    HttpStatusCode Actual)
{
    public bool Pass => Expected == Actual;
}
