using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

public sealed record BrowserSmokeOptions(
    string FrontendBaseUrl,
    string ApiBaseUrl,
    string ReportPath,
    string JsonReportPath,
    string ScreenshotDir,
    string? ChromePath,
    int ChromeDebugPort,
    bool KeepBrowser);

public sealed record BrowserSmokeReport(
    DateTimeOffset GeneratedAt,
    string FrontendBaseUrl,
    string ApiBaseUrl,
    string Driver,
    string Note,
    string AnonymousRedirectPath,
    string SessionRecoveryPath,
    BrowserRedirectResult AdminRootRedirect,
    IReadOnlyList<BrowserRedirectResult> LegacyRedirects,
    IReadOnlyList<BrowserSmokeRoleResult> Results)
{
    public bool Pass => AnonymousRedirectPath == "/auth/login?returnUrl=%2Fadmin%2Fberita"
                        && SessionRecoveryPath == "/admin/skpd"
                        && AdminRootRedirect.Pass
                        && LegacyRedirects.All(result => result.Pass)
                        && Results.All(result => result.Pass);
}

public sealed record BrowserRedirectResult(
    string Source,
    string ExpectedLocation,
    int StatusCode,
    string ActualLocation)
{
    public bool Pass => StatusCode == 307 && ActualLocation == ExpectedLocation;
}

public sealed record BrowserSmokeRoleResult(
    string Key,
    BrowserSmokeUser User,
    string DashboardPath,
    BrowserSmokeMenuResult Menu,
    IReadOnlyList<BrowserRouteResult> AllowedResults,
    IReadOnlyList<BrowserRouteResult> BlockedResults,
    string ScreenshotPath)
{
    public bool Pass =>
        DashboardPath == "/admin/dashboard"
        && Menu.MissingVisible.Count == 0
        && Menu.LeakedHidden.Count == 0
        && AllowedResults.All(result => result.Pass)
        && BlockedResults.All(result => result.Pass);
}

public sealed record BrowserSmokeUser(
    string Username,
    IReadOnlyList<string> Permissions);

public sealed record BrowserSmokeMenuResult(
    IReadOnlyList<string> MissingVisible,
    IReadOnlyList<string> LeakedHidden,
    IReadOnlyList<string> Headings,
    IReadOnlyList<string> TextSample);

public sealed record BrowserRouteResult(
    string Route,
    string FinalPath,
    bool Pass);

internal static class BrowserSmokeRunner
{
    private const int ViewportWidth = 1440;
    private const int ViewportHeight = 1000;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    private static readonly BrowserSmokeScenario[] Scenarios =
    [
        new(
            Key: "sections-only",
            SeedKey: "manage_skpd_sections only",
            ExpandGroups: ["Hero SKPD", "Section SKPD"],
            ExpectedVisible: [
                "Hero SKPD",
                "Section SKPD",
                "Pengaturan Hero",
                "Hero Slider",
                "Daftar Section",
                "Tambah Section",
                "Definisi Section",
            ],
            ExpectedHidden: [
                "Section Template",
                "Katalog Template",
                "Daftar Template",
                "Tambah Template",
            ],
            Allowed: [
                "/admin/sections",
                "/admin/sections/tambah",
                "/admin/section-definitions",
                "/admin/hero",
                "/admin/hero-slides",
            ],
            Blocked: ["/admin/template-sections"]),
        new(
            Key: "templates-only",
            SeedKey: "manage_templates only",
            ExpandGroups: ["Section SKPD", "Katalog Template"],
            ExpectedVisible: [
                "Section SKPD",
                "Definisi Section",
                "Katalog Template",
                "Daftar Template",
                "Tambah Template",
                "Section Template",
            ],
            ExpectedHidden: [
                "Hero SKPD",
                "Pengaturan Hero",
                "Hero Slider",
                "Daftar Section",
                "Tambah Section",
            ],
            Allowed: [
                "/admin/section-definitions",
                "/admin/template-sections",
            ],
            Blocked: [
                "/admin/sections",
                "/admin/sections/tambah",
                "/admin/hero",
                "/admin/hero-slides",
            ]),
        new(
            Key: "hero-only",
            SeedKey: "manage_skpd_hero_settings only",
            ExpandGroups: ["Hero SKPD"],
            ExpectedVisible: [
                "Hero SKPD",
                "Pengaturan Hero",
                "Hero Slider",
            ],
            ExpectedHidden: [
                "Section SKPD",
                "Definisi Section",
                "Daftar Section",
                "Tambah Section",
                "Section Template",
                "Katalog Template",
                "Daftar Template",
                "Tambah Template",
            ],
            Allowed: [
                "/admin/hero",
                "/admin/hero-slides",
            ],
            Blocked: [
                "/admin/sections",
                "/admin/sections/tambah",
                "/admin/section-definitions",
                "/admin/template-sections",
            ]),
    ];

    public static async Task<BrowserSmokeReport> RunAsync(
        IReadOnlyList<BrowserSeed> seeds,
        BrowserSmokeOptions options,
        CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(options.ReportPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(options.JsonReportPath)!);
        Directory.CreateDirectory(options.ScreenshotDir);

        var adminRootRedirect = await CheckRedirectAsync(
            options.FrontendBaseUrl,
            "/admin",
            "/admin/dashboard",
            cancellationToken);
        var legacyRedirects = new[]
        {
            (Source: "/dashboard", Expected: "/admin/dashboard"),
            (Source: "/dashboard/skpd", Expected: "/admin/skpd"),
            (Source: "/dashboard/berita/tambah", Expected: "/admin/berita/tambah"),
            (Source: "/dashboard/skpd?page=2", Expected: "/admin/skpd?page=2"),
        };
        var legacyResults = new List<BrowserRedirectResult>();
        foreach (var redirect in legacyRedirects)
        {
            legacyResults.Add(await CheckRedirectAsync(
                options.FrontendBaseUrl,
                redirect.Source,
                redirect.Expected,
                cancellationToken));
        }

        var port = options.ChromeDebugPort > 0 ? options.ChromeDebugPort : GetFreeTcpPort();
        var chromePath = ResolveChromePath(options.ChromePath);
        var profileDir = Path.Combine(Path.GetTempPath(), $"section-contract-browser-smoke-{Guid.NewGuid():N}");
        Directory.CreateDirectory(profileDir);

        using var chromeProcess = StartChrome(chromePath, port, profileDir);
        try
        {
            await WaitForChromeAsync(port, cancellationToken);

            await using var cdp = await CdpClient.CreateAsync(port, cancellationToken);
            await cdp.SendAsync("Page.enable", cancellationToken: cancellationToken);
            await cdp.SendAsync("Runtime.enable", cancellationToken: cancellationToken);
            await cdp.SendAsync("Network.enable", cancellationToken: cancellationToken);
            await cdp.SendAsync(
                "Emulation.setDeviceMetricsOverride",
                new Dictionary<string, object?>
                {
                    ["width"] = ViewportWidth,
                    ["height"] = ViewportHeight,
                    ["deviceScaleFactor"] = 1,
                    ["mobile"] = false,
                },
                cancellationToken);

            await cdp.SendAsync("Network.clearBrowserCookies", cancellationToken: cancellationToken);
            var anonymousRedirectPath = await NavigateWithOriginalUriAsync(
                cdp,
                options.FrontendBaseUrl,
                "/admin/berita",
                5000,
                cancellationToken);

            var results = new List<BrowserSmokeRoleResult>();
            var sessionRecoveryPath = string.Empty;
            foreach (var scenario in Scenarios)
            {
                var seed = seeds.FirstOrDefault(item =>
                    item.Key.Equals(scenario.SeedKey, StringComparison.OrdinalIgnoreCase));
                if (seed is null)
                    throw new InvalidOperationException($"Browser seed tidak ditemukan: {scenario.SeedKey}");

                var auth = await VerifyOtpToCookiesAsync(seed, options.ApiBaseUrl, cancellationToken);
                await SetAuthCookiesAsync(cdp, auth.Cookies, options, cancellationToken);

                if (sessionRecoveryPath.Length == 0)
                {
                    var accessCookie = auth.Cookies.First(cookie =>
                        cookie.Name.EndsWith("skpd-access", StringComparison.Ordinal));
                    await cdp.SendAsync(
                        "Network.deleteCookies",
                        new Dictionary<string, object?>
                        {
                            ["name"] = accessCookie.Name,
                            ["url"] = GetOrigin(options.FrontendBaseUrl),
                        },
                        cancellationToken);
                    sessionRecoveryPath = await NavigateWithOriginalUriAsync(
                        cdp,
                        options.FrontendBaseUrl,
                        "/admin/skpd",
                        6000,
                        cancellationToken);
                }

                var dashboardPath = await NavigateAndWaitAsync(cdp, options.FrontendBaseUrl, "/admin/dashboard", 3200, cancellationToken);
                await ExpandSidebarGroupsAsync(cdp, scenario.ExpandGroups, cancellationToken);
                var menuInspection = await InspectMenuAsync(cdp, scenario.ExpectedVisible, scenario.ExpectedHidden, cancellationToken);
                var screenshotPath = await SaveScreenshotAsync(cdp, options.ScreenshotDir, scenario.Key, cancellationToken);

                var allowedResults = new List<BrowserRouteResult>();
                foreach (var route in scenario.Allowed)
                {
                    var finalPath = await NavigateAndWaitAsync(cdp, options.FrontendBaseUrl, route, 3000, cancellationToken);
                    allowedResults.Add(new BrowserRouteResult(route, finalPath, finalPath == route));
                }

                var blockedResults = new List<BrowserRouteResult>();
                foreach (var route in scenario.Blocked)
                {
                    var finalPath = await NavigateAndWaitAsync(cdp, options.FrontendBaseUrl, route, 3200, cancellationToken);
                    blockedResults.Add(new BrowserRouteResult(route, finalPath, finalPath == "/admin/dashboard"));
                }

                var missingVisible = menuInspection.VisibleResult
                    .Where(item => !item.Value)
                    .Select(item => item.Key)
                    .ToArray();
                var leakedHidden = menuInspection.HiddenResult
                    .Where(item => item.Value)
                    .Select(item => item.Key)
                    .ToArray();

                results.Add(new BrowserSmokeRoleResult(
                    scenario.Key,
                    auth.User,
                    dashboardPath,
                    new BrowserSmokeMenuResult(
                        missingVisible,
                        leakedHidden,
                        menuInspection.Headings,
                        menuInspection.TextSample),
                    allowedResults,
                    blockedResults,
                    screenshotPath));
            }

            var report = new BrowserSmokeReport(
                DateTimeOffset.Now,
                options.FrontendBaseUrl,
                options.ApiBaseUrl,
                "Chrome CDP headless",
                "Sidebar groups are expanded before visual menu assertions.",
                anonymousRedirectPath,
                sessionRecoveryPath,
                adminRootRedirect,
                legacyResults,
                results);

            await File.WriteAllTextAsync(options.JsonReportPath, JsonSerializer.Serialize(report, JsonOptions), Encoding.UTF8, cancellationToken);
            await File.WriteAllTextAsync(options.ReportPath, BuildMarkdown(report), Encoding.UTF8, cancellationToken);

            return report;
        }
        finally
        {
            if (!options.KeepBrowser)
            {
                TryKill(chromeProcess);
                TryDelete(profileDir);
            }
        }
    }

    private static Process StartChrome(string chromePath, int port, string profileDir)
    {
        var psi = new ProcessStartInfo
        {
            FileName = chromePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
        };

        psi.ArgumentList.Add("--headless=new");
        psi.ArgumentList.Add($"--remote-debugging-port={port}");
        psi.ArgumentList.Add("--remote-allow-origins=*");
        psi.ArgumentList.Add("--disable-gpu");
        psi.ArgumentList.Add("--no-first-run");
        psi.ArgumentList.Add("--no-default-browser-check");
        psi.ArgumentList.Add("--hide-scrollbars");
        psi.ArgumentList.Add($"--window-size={ViewportWidth},{ViewportHeight}");
        psi.ArgumentList.Add($"--user-data-dir={profileDir}");
        psi.ArgumentList.Add("about:blank");

        return Process.Start(psi)
            ?? throw new InvalidOperationException("Gagal menjalankan Chrome untuk browser smoke.");
    }

    private static async Task WaitForChromeAsync(int port, CancellationToken cancellationToken)
    {
        using var client = new HttpClient();
        var endpoint = $"http://127.0.0.1:{port}/json/version";
        var deadline = DateTimeOffset.UtcNow.AddSeconds(20);

        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var response = await client.GetAsync(endpoint, cancellationToken);
                if (response.IsSuccessStatusCode) return;
            }
            catch
            {
                // Chrome is still starting.
            }

            await Task.Delay(250, cancellationToken);
        }

        throw new InvalidOperationException($"Chrome CDP tidak siap pada port {port}.");
    }

    private static async Task<BrowserAuthSession> VerifyOtpToCookiesAsync(
        BrowserSeed seed,
        string apiBaseUrl,
        CancellationToken cancellationToken)
    {
        var baseUri = new Uri(EnsureTrailingSlash(apiBaseUrl));
        using var client = new HttpClient();
        using var verifyResponse = await client.PostAsync(
            new Uri(baseUri, "auth/verify-otp"),
            JsonBody(new { usernameOrEmail = seed.Email, code = seed.Otp }),
            cancellationToken);

        var setCookies = verifyResponse.Headers.TryGetValues("Set-Cookie", out var rawSetCookies)
            ? rawSetCookies.Select(ParseSetCookie).Where(cookie => cookie.Name.Length > 0).ToArray()
            : [];

        if (!verifyResponse.IsSuccessStatusCode)
        {
            var body = await verifyResponse.Content.ReadAsStringAsync(cancellationToken);
            throw new InvalidOperationException(
                $"auth/verify-otp browser smoke gagal untuk {seed.Key}: {(int)verifyResponse.StatusCode} {verifyResponse.StatusCode}. {body}");
        }

        if (!setCookies.Any(cookie => cookie.Name.EndsWith("skpd-access", StringComparison.Ordinal)))
            throw new InvalidOperationException($"Access cookie tidak ditemukan untuk browser smoke {seed.Key}.");

        using var meRequest = new HttpRequestMessage(HttpMethod.Get, new Uri(baseUri, "auth/me"));
        meRequest.Headers.Add("Cookie", string.Join("; ", setCookies.Select(cookie => $"{cookie.Name}={cookie.Value}")));
        using var meResponse = await client.SendAsync(meRequest, cancellationToken);
        if (!meResponse.IsSuccessStatusCode)
        {
            var body = await meResponse.Content.ReadAsStringAsync(cancellationToken);
            throw new InvalidOperationException(
                $"auth/me browser smoke gagal untuk {seed.Key}: {(int)meResponse.StatusCode} {meResponse.StatusCode}. {body}");
        }

        await using var stream = await meResponse.Content.ReadAsStreamAsync(cancellationToken);
        var user = await JsonSerializer.DeserializeAsync<BrowserSmokeUser>(stream, JsonOptions, cancellationToken)
            ?? throw new InvalidOperationException($"Gagal membaca auth/me untuk browser smoke {seed.Key}.");

        return new BrowserAuthSession(setCookies, user);
    }

    private static async Task SetAuthCookiesAsync(
        CdpClient cdp,
        IReadOnlyList<BrowserCookie> cookies,
        BrowserSmokeOptions options,
        CancellationToken cancellationToken)
    {
        await cdp.SendAsync("Network.clearBrowserCookies", cancellationToken: cancellationToken);

        var apiOrigin = GetOrigin(options.ApiBaseUrl);
        foreach (var cookie in cookies)
        {
            var payload = new Dictionary<string, object?>
            {
                ["url"] = apiOrigin,
                ["name"] = cookie.Name,
                ["value"] = cookie.Value,
                ["path"] = string.IsNullOrWhiteSpace(cookie.Path) ? "/" : cookie.Path,
                ["httpOnly"] = cookie.HttpOnly,
                ["secure"] = false,
                ["sameSite"] = cookie.SameSite ?? "Lax",
            };
            if (cookie.ExpiresAtUnixSeconds.HasValue)
                payload["expires"] = cookie.ExpiresAtUnixSeconds.Value;

            await cdp.SendAsync("Network.setCookie", payload, cancellationToken);
        }

        await cdp.SendAsync(
            "Network.setCookie",
            new Dictionary<string, object?>
            {
                ["url"] = options.FrontendBaseUrl,
                ["name"] = "sidebar:state",
                ["value"] = "true",
                ["path"] = "/",
                ["secure"] = false,
                ["sameSite"] = "Lax",
            },
            cancellationToken);
    }

    private static async Task<string> NavigateAndWaitAsync(
        CdpClient cdp,
        string frontendBaseUrl,
        string path,
        int waitMilliseconds,
        CancellationToken cancellationToken)
    {
        await cdp.SendAsync(
            "Page.navigate",
            new Dictionary<string, object?> { ["url"] = $"{frontendBaseUrl.TrimEnd('/')}{path}" },
            cancellationToken);
        await Task.Delay(waitMilliseconds, cancellationToken);

        var result = await EvaluateAsync(cdp, "location.href", cancellationToken);
        var href = result.GetProperty("result").GetProperty("value").GetString() ?? string.Empty;
        return NormalizePath(href);
    }

    private static async Task<string> NavigateWithOriginalUriAsync(
        CdpClient cdp,
        string frontendBaseUrl,
        string path,
        int waitMilliseconds,
        CancellationToken cancellationToken)
    {
        await SetOriginalUriHeaderAsync(cdp, path, cancellationToken);
        await cdp.SendAsync(
            "Page.navigate",
            new Dictionary<string, object?> { ["url"] = $"{frontendBaseUrl.TrimEnd('/')}{path}" },
            cancellationToken);
        await SetOriginalUriHeaderAsync(cdp, null, cancellationToken);
        await Task.Delay(waitMilliseconds, cancellationToken);

        var result = await EvaluateAsync(cdp, "location.href", cancellationToken);
        var href = result.GetProperty("result").GetProperty("value").GetString() ?? string.Empty;
        return NormalizePath(href);
    }

    private static Task SetOriginalUriHeaderAsync(
        CdpClient cdp,
        string? originalUri,
        CancellationToken cancellationToken)
    {
        var headers = new Dictionary<string, string>();
        if (!string.IsNullOrWhiteSpace(originalUri)) headers["X-Original-URI"] = originalUri;
        return cdp.SendAsync(
            "Network.setExtraHTTPHeaders",
            new Dictionary<string, object?> { ["headers"] = headers },
            cancellationToken);
    }

    private static async Task<BrowserRedirectResult> CheckRedirectAsync(
        string frontendBaseUrl,
        string source,
        string expectedLocation,
        CancellationToken cancellationToken)
    {
        using var handler = new HttpClientHandler { AllowAutoRedirect = false };
        using var client = new HttpClient(handler);
        using var response = await client.GetAsync(
            $"{frontendBaseUrl.TrimEnd('/')}{source}",
            cancellationToken);
        var location = response.Headers.Location?.OriginalString ?? string.Empty;
        if (Uri.TryCreate(location, UriKind.Absolute, out var absoluteLocation))
            location = absoluteLocation.PathAndQuery;
        return new BrowserRedirectResult(
            source,
            expectedLocation,
            (int)response.StatusCode,
            location);
    }

    private static async Task ExpandSidebarGroupsAsync(
        CdpClient cdp,
        IReadOnlyList<string> labels,
        CancellationToken cancellationToken)
    {
        var expression = $$"""
        (() => {
          const labels = {{JsonSerializer.Serialize(labels)}};
          function isVisible(el) {
            const style = window.getComputedStyle(el);
            const rect = el.getBoundingClientRect();
            return style.visibility !== 'hidden' && style.display !== 'none' && rect.width > 0 && rect.height > 0;
          }
          const clicked = [];
          for (const label of labels) {
            const buttons = Array.from(document.querySelectorAll('button'));
            const button = buttons.find((el) => isVisible(el) && (el.textContent || '').replace(/\s+/g, ' ').trim().includes(label));
            if (button && button.getAttribute('aria-expanded') !== 'true') {
              button.click();
              clicked.push(label);
            }
          }
          return clicked;
        })()
        """;
        await EvaluateAsync(cdp, expression, cancellationToken);
        await Task.Delay(500, cancellationToken);
    }

    private static async Task<BrowserMenuInspection> InspectMenuAsync(
        CdpClient cdp,
        IReadOnlyList<string> expectedVisible,
        IReadOnlyList<string> expectedHidden,
        CancellationToken cancellationToken)
    {
        var expression = $$"""
        (() => {
          const visible = {{JsonSerializer.Serialize(expectedVisible)}};
          const hidden = {{JsonSerializer.Serialize(expectedHidden)}};
          const candidates = Array.from(document.querySelectorAll('a, button, [role="menuitem"], nav *'));
          function isVisible(el) {
            const style = window.getComputedStyle(el);
            const rect = el.getBoundingClientRect();
            return style.visibility !== 'hidden' && style.display !== 'none' && rect.width > 0 && rect.height > 0;
          }
          const texts = candidates
            .filter(isVisible)
            .map((el) => (el.textContent || '').replace(/\s+/g, ' ').trim())
            .filter(Boolean);
          const allText = texts.join(' | ');
          const visibleResult = Object.fromEntries(visible.map((label) => [label, allText.includes(label)]));
          const hiddenResult = Object.fromEntries(hidden.map((label) => [label, allText.includes(label)]));
          const headings = Array.from(document.querySelectorAll('h1,h2,h3'))
            .map((el) => (el.textContent || '').replace(/\s+/g, ' ').trim())
            .filter(Boolean);
          return { path: location.pathname, title: document.title, headings, visibleResult, hiddenResult, textSample: texts.slice(0, 120) };
        })()
        """;

        var result = await EvaluateAsync(cdp, expression, cancellationToken);
        var value = result.GetProperty("result").GetProperty("value");
        return JsonSerializer.Deserialize<BrowserMenuInspection>(value.GetRawText(), JsonOptions)
            ?? throw new InvalidOperationException("Gagal membaca hasil inspeksi menu browser smoke.");
    }

    private static async Task<JsonElement> EvaluateAsync(
        CdpClient cdp,
        string expression,
        CancellationToken cancellationToken)
    {
        var result = await cdp.SendAsync(
            "Runtime.evaluate",
            new Dictionary<string, object?>
            {
                ["expression"] = expression,
                ["returnByValue"] = true,
                ["awaitPromise"] = true,
            },
            cancellationToken);

        if (result.TryGetProperty("exceptionDetails", out var exceptionDetails))
            throw new InvalidOperationException($"Browser evaluate gagal: {exceptionDetails.GetRawText()}");

        return result;
    }

    private static async Task<string> SaveScreenshotAsync(
        CdpClient cdp,
        string screenshotDir,
        string key,
        CancellationToken cancellationToken)
    {
        var result = await cdp.SendAsync(
            "Page.captureScreenshot",
            new Dictionary<string, object?>
            {
                ["format"] = "png",
                ["captureBeyondViewport"] = false,
            },
            cancellationToken);
        var base64 = result.GetProperty("data").GetString()
            ?? throw new InvalidOperationException("Chrome tidak mengembalikan screenshot.");
        var path = Path.Combine(screenshotDir, $"section-contract-{key}-dashboard.png");
        await File.WriteAllBytesAsync(path, Convert.FromBase64String(base64), cancellationToken);
        return Path.GetFullPath(path);
    }

    private static string BuildMarkdown(BrowserSmokeReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Section Contract Browser Smoke");
        sb.AppendLine();
        sb.AppendLine($"Generated at: {report.GeneratedAt:yyyy-MM-dd HH:mm:ss zzz}");
        sb.AppendLine($"Driver: {report.Driver}");
        sb.AppendLine($"Note: {report.Note}");
        sb.AppendLine($"Frontend: `{report.FrontendBaseUrl}`");
        sb.AppendLine($"API: `{report.ApiBaseUrl}`");
        sb.AppendLine($"Admin root: `{report.AdminRootRedirect.Source}` -> `{report.AdminRootRedirect.ActualLocation}` ({PassFail(report.AdminRootRedirect.Pass)})");
        sb.AppendLine($"Anonymous protected route: `/admin/berita` -> `{report.AnonymousRedirectPath}` ({PassFail(report.AnonymousRedirectPath == "/auth/login?returnUrl=%2Fadmin%2Fberita")})");
        sb.AppendLine($"Expired access with valid refresh: `/admin/skpd` -> `{report.SessionRecoveryPath}` ({PassFail(report.SessionRecoveryPath == "/admin/skpd")})");
        sb.AppendLine();
        sb.AppendLine("Legacy redirects:");
        sb.AppendLine("```text");
        foreach (var redirect in report.LegacyRedirects)
            sb.AppendLine($"{PassFail(redirect.Pass)} {redirect.StatusCode} {redirect.Source} -> {redirect.ActualLocation}");
        sb.AppendLine("```");
        sb.AppendLine();
        sb.AppendLine("| Role | Sidebar | Allowed routes | Blocked redirects | Screenshot | Result |");
        sb.AppendLine("| --- | --- | --- | --- | --- | --- |");
        foreach (var result in report.Results)
        {
            var sidebar = result.Menu.MissingVisible.Count == 0 && result.Menu.LeakedHidden.Count == 0
                ? "PASS"
                : $"FAIL missing={string.Join(", ", result.Menu.MissingVisible)} leaked={string.Join(", ", result.Menu.LeakedHidden)}";
            var allowed = result.AllowedResults.All(item => item.Pass) ? "PASS" : "FAIL";
            var blocked = result.BlockedResults.All(item => item.Pass) ? "PASS" : "FAIL";
            sb.AppendLine($"| {EscapePipe(result.Key)} | {EscapePipe(sidebar)} | {allowed} | {blocked} | `{EscapePipe(result.ScreenshotPath)}` | {PassFail(result.Pass)} |");
        }

        sb.AppendLine();
        foreach (var result in report.Results)
        {
            sb.AppendLine($"## {result.Key}");
            sb.AppendLine();
            sb.AppendLine($"User: `{result.User.Username}`");
            sb.AppendLine($"Permissions: {FormatPermissions(result.User.Permissions)}");
            sb.AppendLine($"Screenshot: `{result.ScreenshotPath}`");
            sb.AppendLine();
            sb.AppendLine("Allowed routes:");
            sb.AppendLine("```text");
            foreach (var route in result.AllowedResults)
                sb.AppendLine($"{PassFail(route.Pass)} {route.Route} -> {route.FinalPath}");
            sb.AppendLine("```");
            sb.AppendLine("Blocked redirects:");
            sb.AppendLine("```text");
            foreach (var route in result.BlockedResults)
                sb.AppendLine($"{PassFail(route.Pass)} {route.Route} -> {route.FinalPath}");
            sb.AppendLine("```");
            if (result.Menu.MissingVisible.Count > 0 || result.Menu.LeakedHidden.Count > 0)
            {
                sb.AppendLine($"Sidebar missing visible labels: {string.Join(", ", result.Menu.MissingVisible.DefaultIfEmpty("-"))}");
                sb.AppendLine($"Sidebar leaked hidden labels: {string.Join(", ", result.Menu.LeakedHidden.DefaultIfEmpty("-"))}");
            }
            sb.AppendLine();
        }

        return sb.ToString();
    }

    private static string ResolveChromePath(string? configuredPath)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            if (File.Exists(configuredPath)) return configuredPath;
            throw new FileNotFoundException("Chrome path tidak ditemukan.", configuredPath);
        }

        var candidates = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft", "Edge", "Application", "msedge.exe"),
        };

        var path = candidates.FirstOrDefault(File.Exists);
        if (path is not null) return path;

        throw new FileNotFoundException("Chrome atau Edge tidak ditemukan. Pakai opsi --chrome-path untuk menentukan executable browser.");
    }

    private static int GetFreeTcpPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static BrowserCookie ParseSetCookie(string raw)
    {
        var segments = raw.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0) return new BrowserCookie(string.Empty, string.Empty, "/", false, false, null, null);

        var nameValueIndex = segments[0].IndexOf('=');
        if (nameValueIndex <= 0) return new BrowserCookie(string.Empty, string.Empty, "/", false, false, null, null);

        var name = segments[0][..nameValueIndex];
        var value = segments[0][(nameValueIndex + 1)..];
        var path = "/";
        var httpOnly = false;
        var secure = false;
        string? sameSite = null;
        double? expiresAtUnixSeconds = null;

        foreach (var segment in segments.Skip(1))
        {
            var equalsIndex = segment.IndexOf('=');
            var key = equalsIndex >= 0 ? segment[..equalsIndex] : segment;
            var optionValue = equalsIndex >= 0 ? segment[(equalsIndex + 1)..] : string.Empty;

            if (key.Equals("Path", StringComparison.OrdinalIgnoreCase))
                path = optionValue;
            else if (key.Equals("HttpOnly", StringComparison.OrdinalIgnoreCase))
                httpOnly = true;
            else if (key.Equals("Secure", StringComparison.OrdinalIgnoreCase))
                secure = true;
            else if (key.Equals("SameSite", StringComparison.OrdinalIgnoreCase))
                sameSite = optionValue.Equals("Strict", StringComparison.OrdinalIgnoreCase)
                    ? "Strict"
                    : optionValue.Equals("None", StringComparison.OrdinalIgnoreCase)
                        ? "None"
                        : "Lax";
            else if (key.Equals("Expires", StringComparison.OrdinalIgnoreCase)
                     && DateTimeOffset.TryParse(optionValue, out var expiresAt))
                expiresAtUnixSeconds = expiresAt.ToUnixTimeSeconds();
        }

        return new BrowserCookie(name, value, path, httpOnly, secure, sameSite, expiresAtUnixSeconds);
    }

    private static string GetOrigin(string url)
    {
        var uri = new Uri(url);
        return uri.GetLeftPart(UriPartial.Authority);
    }

    private static string NormalizePath(string url)
    {
        return Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.PathAndQuery : url;
    }

    private static string EnsureTrailingSlash(string value)
    {
        return value.EndsWith("/", StringComparison.Ordinal) ? value : $"{value}/";
    }

    private static StringContent JsonBody<T>(T value)
    {
        return new StringContent(
            JsonSerializer.Serialize(value),
            Encoding.UTF8,
            "application/json");
    }

    private static string PassFail(bool value) => value ? "PASS" : "FAIL";

    private static string FormatPermissions(IReadOnlyList<string> permissions)
    {
        return permissions.Count == 0
            ? "-"
            : string.Join(", ", permissions.Select(item => $"`{item}`"));
    }

    private static string EscapePipe(string value) => value.Replace("|", "\\|", StringComparison.Ordinal);

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch
        {
            // Best-effort cleanup only.
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Best-effort cleanup only.
        }
    }
}

internal sealed class CdpClient : IAsyncDisposable
{
    private readonly ClientWebSocket _socket = new();
    private readonly Dictionary<int, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly CancellationTokenSource _receiveCts = new();
    private int _nextId;

    private CdpClient() { }

    public static async Task<CdpClient> CreateAsync(int port, CancellationToken cancellationToken)
    {
        using var http = new HttpClient();
        using var request = new HttpRequestMessage(
            HttpMethod.Put,
            $"http://127.0.0.1:{port}/json/new?{Uri.EscapeDataString("about:blank")}");
        using var response = await http.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        var webSocketDebuggerUrl = doc.RootElement.GetProperty("webSocketDebuggerUrl").GetString()
            ?? throw new InvalidOperationException("Chrome CDP target tidak memiliki WebSocket URL.");

        var client = new CdpClient();
        await client._socket.ConnectAsync(new Uri(webSocketDebuggerUrl), cancellationToken);
        _ = client.ReceiveLoopAsync(client._receiveCts.Token);
        return client;
    }

    public async Task<JsonElement> SendAsync(
        string method,
        object? parameters = null,
        CancellationToken cancellationToken = default)
    {
        var id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);

        lock (_pending)
        {
            _pending[id] = tcs;
        }

        var payload = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object?>
        {
            ["id"] = id,
            ["method"] = method,
            ["params"] = parameters ?? new Dictionary<string, object?>(),
        });

        await _socket.SendAsync(payload, WebSocketMessageType.Text, true, cancellationToken);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var timeoutTask = Task.Delay(TimeSpan.FromSeconds(25), timeoutCts.Token);
        var completed = await Task.WhenAny(tcs.Task, timeoutTask);
        if (completed == timeoutTask)
        {
            lock (_pending)
            {
                _pending.Remove(id);
            }

            throw new TimeoutException($"CDP timeout: {method}");
        }

        await timeoutCts.CancelAsync();
        return await tcs.Task;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await _receiveCts.CancelAsync();
            if (_socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await _socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
        }
        catch
        {
            // Best-effort shutdown only.
        }
        finally
        {
            _socket.Dispose();
            _receiveCts.Dispose();
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken cancellationToken)
    {
        var buffer = new byte[16 * 1024];
        while (!cancellationToken.IsCancellationRequested && _socket.State == WebSocketState.Open)
        {
            using var message = new MemoryStream();
            WebSocketReceiveResult receive;
            do
            {
                receive = await _socket.ReceiveAsync(buffer, cancellationToken);
                if (receive.MessageType == WebSocketMessageType.Close) return;
                message.Write(buffer, 0, receive.Count);
            }
            while (!receive.EndOfMessage);

            using var doc = JsonDocument.Parse(message.ToArray());
            if (!doc.RootElement.TryGetProperty("id", out var idElement)) continue;

            var id = idElement.GetInt32();
            TaskCompletionSource<JsonElement>? tcs;
            lock (_pending)
            {
                if (!_pending.TryGetValue(id, out tcs)) continue;
                _pending.Remove(id);
            }

            if (doc.RootElement.TryGetProperty("error", out var error))
            {
                tcs.TrySetException(new InvalidOperationException($"CDP error: {error.GetRawText()}"));
                continue;
            }

            var result = doc.RootElement.TryGetProperty("result", out var resultElement)
                ? resultElement.Clone()
                : JsonDocument.Parse("{}").RootElement.Clone();
            tcs.TrySetResult(result);
        }
    }
}

internal sealed record BrowserSmokeScenario(
    string Key,
    string SeedKey,
    IReadOnlyList<string> ExpandGroups,
    IReadOnlyList<string> ExpectedVisible,
    IReadOnlyList<string> ExpectedHidden,
    IReadOnlyList<string> Allowed,
    IReadOnlyList<string> Blocked);

internal sealed record BrowserAuthSession(
    IReadOnlyList<BrowserCookie> Cookies,
    BrowserSmokeUser User);

internal sealed record BrowserCookie(
    string Name,
    string Value,
    string Path,
    bool HttpOnly,
    bool Secure,
    string? SameSite,
    double? ExpiresAtUnixSeconds);

internal sealed record BrowserMenuInspection(
    string Path,
    string Title,
    IReadOnlyList<string> Headings,
    Dictionary<string, bool> VisibleResult,
    Dictionary<string, bool> HiddenResult,
    IReadOnlyList<string> TextSample);
