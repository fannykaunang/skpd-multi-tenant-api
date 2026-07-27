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
    BrowserPreflightResult QaRewritePreflight,
    string AnonymousRedirectPath,
    string SessionRecoveryPath,
    BrowserRedirectResult AdminRootRedirect,
    IReadOnlyList<BrowserRedirectResult> LegacyRedirects,
    IReadOnlyList<BrowserSmokeRoleResult> Results)
{
    public bool Pass => QaRewritePreflight.Pass
                        && AnonymousRedirectPath == "/auth/login?returnUrl=%2Fadmin%2Fberita"
                        && SessionRecoveryPath == "/admin/skpd"
                        && AdminRootRedirect.Pass
                        && LegacyRedirects.All(result => result.Pass)
                        && Results.All(result => result.Pass);
}

public sealed record BrowserPreflightResult(
    string Label,
    int FrontendStatus,
    int CsrfStatus,
    int PublicApiStatus,
    string FailureReason)
{
    public bool Pass => FrontendStatus > 0
                        && FrontendStatus < 500
                        && CsrfStatus == 200
                        && PublicApiStatus != 404
                        && PublicApiStatus < 500
                        && string.IsNullOrWhiteSpace(FailureReason);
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
    BrowserAuthProbe Auth,
    string DashboardPath,
    BrowserSmokeMenuResult Menu,
    IReadOnlyList<BrowserRouteResult> AllowedResults,
    IReadOnlyList<BrowserRouteResult> BlockedResults,
    string ScreenshotPath)
{
    public bool Pass =>
        Auth.Pass
        && DashboardPath == "/admin/dashboard"
        && Menu.MissingVisible.Count == 0
        && Menu.LeakedHidden.Count == 0
        && AllowedResults.All(result => result.Pass)
        && BlockedResults.All(result => result.Pass);
}

public sealed record BrowserSmokeUser(
    string Id,
    string Username,
    int? SkpdId,
    IReadOnlyList<string> Roles,
    IReadOnlyList<string> Permissions,
    bool IsSuperAdmin);

public sealed record BrowserAuthProbe(
    int CsrfStatus,
    int VerifyOtpStatus,
    int AuthMeStatus,
    string FinalPath,
    IReadOnlyList<BrowserCookieMetadata> Cookies,
    string FailureReason)
{
    public bool Pass => CsrfStatus == 200
                        && VerifyOtpStatus == 200
                        && AuthMeStatus == 200
                        && string.IsNullOrWhiteSpace(FailureReason);
}

public sealed record BrowserCookieMetadata(
    string Name,
    string Domain,
    string Path,
    bool Secure,
    bool HttpOnly,
    string SameSite,
    bool HasExpiry);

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
        Func<string, CancellationToken, Task<string>> getOtpAsync,
        CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(options.ReportPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(options.JsonReportPath)!);
        Directory.CreateDirectory(options.ScreenshotDir);

        var qaRewritePreflight = await RunQaRewritePreflightAsync(options, cancellationToken);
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

            var sessionRecoveryPath = string.Empty;
            if (qaRewritePreflight.Pass)
            {
                var recoverySeed = seeds.First();
                var recoveryAuth = await LoginSameOriginAsync(cdp, recoverySeed, options.FrontendBaseUrl, getOtpAsync, cancellationToken);
                if (recoveryAuth.Probe.Pass)
                {
                    await DeleteAccessCookieAsync(cdp, options.FrontendBaseUrl, cancellationToken);
                    sessionRecoveryPath = await NavigateWithOriginalUriAsync(
                        cdp,
                        options.FrontendBaseUrl,
                        "/admin/skpd",
                        6000,
                        cancellationToken);
                    sessionRecoveryPath = await WaitForNormalizedPathAsync(
                        cdp,
                        "/admin/skpd",
                        sessionRecoveryPath,
                        TimeSpan.FromSeconds(15),
                        cancellationToken);
                }
                else
                {
                    sessionRecoveryPath = $"browser-auth-failed:{recoveryAuth.Probe.FailureReason}";
                }
            }
            else
            {
                sessionRecoveryPath = "SKIPPED qa-api-rewrite-not-active";
            }

            var results = new List<BrowserSmokeRoleResult>();
            foreach (var scenario in Scenarios)
            {
                var seed = seeds.FirstOrDefault(item =>
                    item.Key.Equals(scenario.SeedKey, StringComparison.OrdinalIgnoreCase));
                if (seed is null)
                    throw new InvalidOperationException($"Browser seed tidak ditemukan: {scenario.SeedKey}");

                BrowserAuthSession auth;
                if (qaRewritePreflight.Pass)
                {
                    auth = await LoginSameOriginAsync(cdp, seed, options.FrontendBaseUrl, getOtpAsync, cancellationToken);
                    await SetSidebarCookieAsync(cdp, options, cancellationToken);
                }
                else
                {
                    auth = new BrowserAuthSession(
                        new BrowserAuthProbe(0, 0, 0, "SKIPPED", [], "qa-api-rewrite-not-active"),
                        new BrowserSmokeUser(string.Empty, seed.Username, null, [], [], false));
                }

                var allowedResults = new List<BrowserRouteResult>();
                var blockedResults = new List<BrowserRouteResult>();
                var dashboardPath = "SKIPPED";
                BrowserMenuInspection menuInspection = BrowserMenuInspection.Empty;
                var screenshotPath = string.Empty;

                if (auth.Probe.Pass)
                {
                    dashboardPath = await NavigateAndWaitAsync(cdp, options.FrontendBaseUrl, "/admin/dashboard", 3200, cancellationToken);
                    if (dashboardPath.StartsWith("/admin/", StringComparison.Ordinal))
                    {
                        menuInspection = await InspectMenuWithRetryAsync(
                            cdp,
                            scenario.ExpandGroups,
                            scenario.ExpectedVisible,
                            scenario.ExpectedHidden,
                            TimeSpan.FromSeconds(15),
                            cancellationToken);
                        screenshotPath = await SaveScreenshotAsync(cdp, options.ScreenshotDir, scenario.Key, cancellationToken);

                        foreach (var route in scenario.Allowed)
                        {
                            var finalPath = await NavigateAndWaitAsync(cdp, options.FrontendBaseUrl, route, 3000, cancellationToken);
                            allowedResults.Add(new BrowserRouteResult(route, finalPath, finalPath == route));
                        }

                        foreach (var route in scenario.Blocked)
                        {
                            var finalPath = await NavigateAndWaitAsync(cdp, options.FrontendBaseUrl, route, 3200, cancellationToken);
                            finalPath = await WaitForNormalizedPathAsync(
                                cdp,
                                "/admin/dashboard",
                                finalPath,
                                TimeSpan.FromSeconds(15),
                                cancellationToken);
                            blockedResults.Add(new BrowserRouteResult(route, finalPath, finalPath == "/admin/dashboard"));
                        }
                    }
                    else
                    {
                        screenshotPath = await SaveScreenshotAsync(cdp, options.ScreenshotDir, scenario.Key, cancellationToken);
                        foreach (var route in scenario.Allowed)
                            allowedResults.Add(new BrowserRouteResult(route, dashboardPath, false));
                        foreach (var route in scenario.Blocked)
                            blockedResults.Add(new BrowserRouteResult(route, dashboardPath, false));
                    }
                }
                else
                {
                    foreach (var route in scenario.Allowed)
                        allowedResults.Add(new BrowserRouteResult(route, "SKIPPED browser-auth-failed", false));
                    foreach (var route in scenario.Blocked)
                        blockedResults.Add(new BrowserRouteResult(route, "SKIPPED browser-auth-failed", false));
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
                    auth.Probe,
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
                "QA permission profiles use same-origin browser auth before visual assertions.",
                qaRewritePreflight,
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

    private static async Task<BrowserPreflightResult> RunQaRewritePreflightAsync(
        BrowserSmokeOptions options,
        CancellationToken cancellationToken)
    {
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        var frontendStatus = 0;
        var csrfStatus = 0;
        var publicStatus = 0;
        var failure = string.Empty;

        try
        {
            using var frontend = await client.GetAsync(options.FrontendBaseUrl.TrimEnd('/') + "/", cancellationToken);
            frontendStatus = (int)frontend.StatusCode;

            using var csrf = await client.GetAsync(options.FrontendBaseUrl.TrimEnd('/') + "/api/v1/auth/csrf", cancellationToken);
            csrfStatus = (int)csrf.StatusCode;
            if (csrfStatus == 404)
                failure = "qa-api-rewrite-not-active";

            using var publicApi = await client.GetAsync(options.FrontendBaseUrl.TrimEnd('/') + "/api/v1/auth/me", cancellationToken);
            publicStatus = (int)publicApi.StatusCode;
            if (string.IsNullOrWhiteSpace(failure) && publicStatus == 404)
                failure = "qa-api-rewrite-auth-me-check-404";
        }
        catch (Exception ex)
        {
            failure = $"preflight-error:{ex.GetType().Name}";
        }

        return new BrowserPreflightResult(
            "QA same-origin API rewrite preflight",
            frontendStatus,
            csrfStatus,
            publicStatus,
            failure);
    }

    private static async Task<BrowserAuthSession> LoginSameOriginAsync(
        CdpClient cdp,
        BrowserSeed seed,
        string frontendBaseUrl,
        Func<string, CancellationToken, Task<string>> getOtpAsync,
        CancellationToken cancellationToken)
    {
        await cdp.SendAsync("Network.clearBrowserCookies", cancellationToken: cancellationToken);
        await cdp.SendAsync(
            "Page.navigate",
            new Dictionary<string, object?> { ["url"] = frontendBaseUrl.TrimEnd('/') + "/" },
            cancellationToken);
        await Task.Delay(1000, cancellationToken);

        var csrfExpression = """
        (async () => {
          const result = {
            csrfStatus: 0,
            finalPath: location.pathname + location.search,
            failureReason: '',
            csrfToken: ''
          };
          try {
            const csrf = await fetch('/api/v1/auth/csrf', { credentials: 'same-origin', cache: 'no-store' });
            result.csrfStatus = csrf.status;
            if (!csrf.ok) {
              result.failureReason = `csrf-${csrf.status}`;
              return result;
            }
            const csrfBody = await csrf.json();
            const csrfToken = csrfBody.token;
            result.csrfToken = csrfToken;
            return result;
          } catch (error) {
            result.failureReason = `exception:${error && error.name ? error.name : 'Error'}`;
            return result;
          }
        })()
        """;

        var csrf = await EvaluateJsonAsync<SameOriginCsrfResult>(cdp, csrfExpression, cancellationToken)
            ?? new SameOriginCsrfResult(FailureReason: "csrf-result-empty");
        var otp = string.IsNullOrWhiteSpace(csrf.FailureReason)
            ? await getOtpAsync(seed.Email, cancellationToken)
            : string.Empty;

        var verifyExpression = $$"""
        (async () => {
          const result = {
            verifyOtpStatus: 0,
            authMeStatus: 0,
            finalPath: location.pathname + location.search,
            failureReason: '',
            user: null
          };
          try {
            const verify = await fetch('/api/v1/auth/verify-otp', {
              method: 'POST',
              credentials: 'same-origin',
              headers: { 'Content-Type': 'application/json', 'X-CSRF-TOKEN': {{JsonSerializer.Serialize(csrf.CsrfToken ?? string.Empty)}} },
              body: JSON.stringify({ usernameOrEmail: {{JsonSerializer.Serialize(seed.Email)}}, code: {{JsonSerializer.Serialize(otp)}} })
            });
            result.verifyOtpStatus = verify.status;
            if (!verify.ok) {
              result.failureReason = `verify-otp-${verify.status}`;
              return result;
            }

            const me = await fetch('/api/v1/auth/me', { credentials: 'same-origin', cache: 'no-store' });
            result.authMeStatus = me.status;
            if (!me.ok) {
              result.failureReason = `auth-me-${me.status}`;
              return result;
            }
            result.user = await me.json();
            result.finalPath = location.pathname + location.search;
            return result;
          } catch (error) {
            result.failureReason = `exception:${error && error.name ? error.name : 'Error'}`;
            return result;
          }
        })()
        """;

        var verify = string.IsNullOrWhiteSpace(csrf.FailureReason)
            ? await EvaluateJsonAsync<SameOriginVerifyResult>(cdp, verifyExpression, cancellationToken)
            : new SameOriginVerifyResult(FailureReason: csrf.FailureReason);
        var auth = new SameOriginAuthResult(
            csrf.CsrfStatus,
            verify?.VerifyOtpStatus ?? 0,
            verify?.AuthMeStatus ?? 0,
            verify?.FinalPath,
            string.IsNullOrWhiteSpace(csrf.FailureReason) ? verify?.FailureReason : csrf.FailureReason,
            verify?.User);

        var cookies = await GetCookieMetadataAsync(cdp, frontendBaseUrl, cancellationToken);
        var user = auth.User is not null
            ? new BrowserSmokeUser(
                auth.User.Id,
                auth.User.Username,
                auth.User.SkpdId,
                auth.User.Roles,
                auth.User.Permissions,
                auth.User.IsSuperAdmin)
            : new BrowserSmokeUser(string.Empty, seed.Username, null, [], [], false);

        return new BrowserAuthSession(
            new BrowserAuthProbe(
                auth.CsrfStatus,
                auth.VerifyOtpStatus,
                auth.AuthMeStatus,
                auth.FinalPath ?? string.Empty,
                cookies,
                auth.FailureReason ?? string.Empty),
            user);
    }

    private static async Task DeleteAccessCookieAsync(
        CdpClient cdp,
        string frontendBaseUrl,
        CancellationToken cancellationToken)
    {
        await cdp.SendAsync(
            "Network.deleteCookies",
            new Dictionary<string, object?>
            {
                ["name"] = "skpd-access",
                ["url"] = GetOrigin(frontendBaseUrl),
            },
            cancellationToken);
    }

    private static async Task SetSidebarCookieAsync(
        CdpClient cdp,
        BrowserSmokeOptions options,
        CancellationToken cancellationToken)
    {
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

    private static async Task<string> WaitForNormalizedPathAsync(
        CdpClient cdp,
        string expectedPath,
        string initialPath,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var currentPath = initialPath;
        var deadline = DateTime.UtcNow + timeout;
        while (currentPath != expectedPath && DateTime.UtcNow < deadline)
        {
            await Task.Delay(250, cancellationToken);
            var result = await EvaluateAsync(cdp, "location.href", cancellationToken);
            var href = result.GetProperty("result").GetProperty("value").GetString() ?? string.Empty;
            currentPath = NormalizePath(href);
        }

        return currentPath;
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

    private static async Task<BrowserMenuInspection> InspectMenuWithRetryAsync(
        CdpClient cdp,
        IReadOnlyList<string> groupLabels,
        IReadOnlyList<string> expectedVisible,
        IReadOnlyList<string> expectedHidden,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + timeout;
        BrowserMenuInspection inspection;
        do
        {
            await ExpandSidebarGroupsAsync(cdp, groupLabels, cancellationToken);
            inspection = await InspectMenuAsync(cdp, expectedVisible, expectedHidden, cancellationToken);
            if (inspection.VisibleResult.All(item => item.Value))
                return inspection;
            await Task.Delay(250, cancellationToken);
        }
        while (DateTime.UtcNow < deadline);

        return inspection;
    }

    private static async Task<T?> EvaluateJsonAsync<T>(
        CdpClient cdp,
        string expression,
        CancellationToken cancellationToken)
    {
        var result = await EvaluateAsync(cdp, expression, cancellationToken);
        var value = result.GetProperty("result").GetProperty("value");
        return JsonSerializer.Deserialize<T>(value.GetRawText(), JsonOptions);
    }

    private static async Task<IReadOnlyList<BrowserCookieMetadata>> GetCookieMetadataAsync(
        CdpClient cdp,
        string frontendBaseUrl,
        CancellationToken cancellationToken)
    {
        var result = await cdp.SendAsync(
            "Network.getCookies",
            new Dictionary<string, object?> { ["urls"] = new[] { GetOrigin(frontendBaseUrl) } },
            cancellationToken);

        if (!result.TryGetProperty("cookies", out var cookies) || cookies.ValueKind != JsonValueKind.Array)
            return [];

        var list = new List<BrowserCookieMetadata>();
        foreach (var cookie in cookies.EnumerateArray())
        {
            var name = cookie.GetProperty("name").GetString() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(name)) continue;
            list.Add(new BrowserCookieMetadata(
                name,
                cookie.TryGetProperty("domain", out var domain) ? domain.GetString() ?? string.Empty : string.Empty,
                cookie.TryGetProperty("path", out var path) ? path.GetString() ?? string.Empty : string.Empty,
                cookie.TryGetProperty("secure", out var secure) && secure.GetBoolean(),
                cookie.TryGetProperty("httpOnly", out var httpOnly) && httpOnly.GetBoolean(),
                cookie.TryGetProperty("sameSite", out var sameSite) ? sameSite.GetString() ?? string.Empty : string.Empty,
                cookie.TryGetProperty("expires", out var expires)
                && expires.ValueKind == JsonValueKind.Number
                && expires.GetDouble() > 0));
        }

        return list
            .OrderBy(item => item.Name, StringComparer.Ordinal)
            .ToArray();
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
        sb.AppendLine($"QA same-origin rewrite preflight: {PassFail(report.QaRewritePreflight.Pass)} "
                      + $"frontend={report.QaRewritePreflight.FrontendStatus} "
                      + $"csrf={report.QaRewritePreflight.CsrfStatus} "
                      + $"publicApi={report.QaRewritePreflight.PublicApiStatus} "
                      + $"reason={EscapePipe(report.QaRewritePreflight.FailureReason.DefaultIfEmptyDash())}");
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
        sb.AppendLine("| QA permission profile | Sidebar | Allowed routes | Blocked redirects | Screenshot | Result |");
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
            sb.AppendLine($"User ID: `{result.User.Id.DefaultIfEmptyDash()}`");
            sb.AppendLine($"SKPD ID: `{(result.User.SkpdId.HasValue ? result.User.SkpdId.Value.ToString() : "-")}`");
            sb.AppendLine($"Roles: {FormatPermissions(result.User.Roles)}");
            sb.AppendLine($"Permissions: {FormatPermissions(result.User.Permissions)}");
            sb.AppendLine($"Browser auth: {PassFail(result.Auth.Pass)} "
                          + $"csrf={result.Auth.CsrfStatus} "
                          + $"verifyOtp={result.Auth.VerifyOtpStatus} authMe={result.Auth.AuthMeStatus} "
                          + $"reason={result.Auth.FailureReason.DefaultIfEmptyDash()}");
            if (result.Auth.Cookies.Count > 0)
            {
                sb.AppendLine("Cookie metadata:");
                sb.AppendLine("```text");
                foreach (var cookie in result.Auth.Cookies)
                {
                    sb.AppendLine($"{cookie.Name}; domain={cookie.Domain}; path={cookie.Path}; secure={cookie.Secure}; httpOnly={cookie.HttpOnly}; sameSite={cookie.SameSite.DefaultIfEmptyDash()}; expiry={cookie.HasExpiry}");
                }
                sb.AppendLine("```");
            }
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

    private static string GetOrigin(string url)
    {
        var uri = new Uri(url);
        return uri.GetLeftPart(UriPartial.Authority);
    }

    private static string NormalizePath(string url)
    {
        return Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.PathAndQuery : url;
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
    BrowserAuthProbe Probe,
    BrowserSmokeUser User);

internal sealed record SameOriginCsrfResult(
    int CsrfStatus = 0,
    string? FinalPath = null,
    string? FailureReason = null,
    string? CsrfToken = null);

internal sealed record SameOriginVerifyResult(
    int VerifyOtpStatus = 0,
    int AuthMeStatus = 0,
    string? FinalPath = null,
    string? FailureReason = null,
    BrowserSmokeUser? User = null);

internal sealed record SameOriginAuthResult(
    int CsrfStatus = 0,
    int VerifyOtpStatus = 0,
    int AuthMeStatus = 0,
    string? FinalPath = null,
    string? FailureReason = null,
    BrowserSmokeUser? User = null);

internal sealed record BrowserMenuInspection(
    string Path,
    string Title,
    IReadOnlyList<string> Headings,
    Dictionary<string, bool> VisibleResult,
    Dictionary<string, bool> HiddenResult,
    IReadOnlyList<string> TextSample)
{
    public static BrowserMenuInspection Empty { get; } = new(
        string.Empty,
        string.Empty,
        [],
        [],
        [],
        []);
}

internal static class BrowserSmokeReportFormatting
{
    public static string DefaultIfEmptyDash(this string? value) =>
        string.IsNullOrWhiteSpace(value) ? "-" : value;
}
