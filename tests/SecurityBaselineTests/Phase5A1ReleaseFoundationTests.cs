using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using skpd_multi_tenant_api.Endpoints;
using skpd_multi_tenant_api.Options;
using skpd_multi_tenant_api.Services;
using CustomCssPilotQa;
using Xunit;

namespace SecurityBaselineTests;

public sealed class Phase5A1ReleaseFoundationTests
{
    [Theory]
    [InlineData(0, 1, 2)]
    [InlineData(7, 8, 9)]
    public void CustomCssRecurringQa_UsesRelativeVersions(
        int baseline,
        int expectedPublish,
        int expectedSecondPublish)
    {
        var contract = new CustomCssRecurringQaContract(
            33,
            15,
            "qa-render-contract.merauke.go.id",
            baseline,
            null);

        contract.EnsureDedicatedFixture("qa-render-contract.merauke.go.id");
        Assert.Equal(expectedPublish, contract.PublishVersion);
        Assert.Equal(expectedSecondPublish, contract.SecondPublishVersion);
        Assert.Throws<InvalidOperationException>(() =>
            contract.EnsureDedicatedFixture("bapperida.merauke.go.id"));
    }

    [Fact]
    public void LocalEnvironmentBootstrap_LoadsDevelopmentButIgnoresProductionFile()
    {
        var loadedPath = string.Empty;
        var development = LocalEnvironmentBootstrap.Load(
            Environments.Development,
            ".env.local",
            null,
            _ => true,
            path => loadedPath = path);

        Assert.True(development.Loaded);
        Assert.Equal(".env.local", loadedPath);

        var production = LocalEnvironmentBootstrap.Load(
            Environments.Production,
            ".env.local",
            "true",
            _ => throw new InvalidOperationException("production checked local file"),
            _ => throw new InvalidOperationException("production loaded local file"));
        Assert.False(production.Loaded);
        Assert.Equal("os-environment", production.SourceCategory);
    }

    [Fact]
    public void LocalEnvironmentBootstrap_QaRequiresExplicitFlagAndUnknownEnvironmentFails()
    {
        Assert.False(LocalEnvironmentBootstrap.Load("QA", ".env.local", null, _ => true).Loaded);
        Assert.True(LocalEnvironmentBootstrap.Load("QA", ".env.local", "true", _ => true, _ => { }).Loaded);
        Assert.Throws<InvalidOperationException>(() =>
            LocalEnvironmentBootstrap.Load("qa", ".env.local", "true"));
    }

    [Fact]
    public void QaDatabaseMutationGuard_RequiresFlagEnvironmentAndExactTargetAllowlist()
    {
        const string connection = "Server=127.0.0.1;Port=3307;Database=qa_db;User ID=qa;Password=secret-value";
        var allowed = QaDatabaseMutationGuard.Authorize(
            "QA",
            connection,
            "true",
            "127.0.0.1:3307",
            "qa_db");

        Assert.StartsWith("qa-db:", allowed.SafeDatabaseLabel);
        Assert.DoesNotContain("qa_db", allowed.SafeDatabaseLabel);

        AssertQaGuardDenied(Environments.Production, connection, "true", "127.0.0.1:3307", "qa_db");
        AssertQaGuardDenied("QA", connection, null, "127.0.0.1:3307", "qa_db");
        AssertQaGuardDenied("QA", connection, "true", "localhost:3307", "qa_db");
    }

    [Fact]
    public void ProductionSafety_RejectsQaFlagsWithoutLoggingValues()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ALLOW_QA_DATABASE_MUTATION"] = "true"
            })
            .Build();

        var error = Assert.Throws<InvalidOperationException>(() =>
            DeploymentSafetyValidator.Validate(Environments.Production, configuration));
        Assert.Contains("ALLOW_QA_DATABASE_MUTATION", error.Message);
        Assert.DoesNotContain("true", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CorsAndOpenApi_UseCanonicalProductionSafeContracts()
    {
        Assert.Equal("Cors", AppCorsOptions.SectionName);
        Assert.True(OpenApiPolicy.Resolve(Environments.Development, null));
        Assert.True(OpenApiPolicy.Resolve("QA", null));
        Assert.False(OpenApiPolicy.Resolve(Environments.Staging, null));
        Assert.False(OpenApiPolicy.Resolve(Environments.Production, null));
        Assert.Throws<InvalidOperationException>(() =>
            OpenApiPolicy.Resolve(Environments.Production, true));
    }

    [Fact]
    public async Task DatabaseReadinessHealthCheck_ReturnsHealthyAndDoesNotLeakFailure()
    {
        var healthy = new DatabaseReadinessHealthCheck(new StubReadinessProbe(true));
        Assert.Equal(
            HealthStatus.Healthy,
            (await healthy.CheckHealthAsync(new HealthCheckContext())).Status);

        var failure = new DatabaseReadinessHealthCheck(
            new StubReadinessProbe(new InvalidOperationException("Server=internal;Password=secret")));
        var result = await failure.CheckHealthAsync(new HealthCheckContext());
        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Null(result.Exception);
        Assert.Null(result.Description);
    }

    [Theory]
    [InlineData(true, HttpStatusCode.OK)]
    [InlineData(false, HttpStatusCode.ServiceUnavailable)]
    public async Task HealthEndpoints_ExposeMinimalLiveAndReadyResponses(
        bool databaseHealthy,
        HttpStatusCode expectedReadyStatus)
    {
        await using var app = await CreateHealthAppAsync(databaseHealthy);
        using var client = app.GetTestClient();

        using var live = await client.GetAsync("/health/live");
        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        Assert.Equal("no-store", live.Headers.CacheControl?.ToString());
        Assert.Equal("nosniff", live.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("healthy", (await ReadHealthStatusAsync(live)));

        using var ready = await client.GetAsync("/health/ready");
        Assert.Equal(expectedReadyStatus, ready.StatusCode);
        var body = await ready.Content.ReadAsStringAsync();
        Assert.DoesNotContain("database", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("internal", body, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(databaseHealthy ? "healthy" : "unhealthy", await ReadHealthStatusAsync(ready));
    }

    [Fact]
    public void MigrationBundle_HasExpectedTrackedGitBlobChecksums()
    {
        var expected = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["001_schema_contract_alignment.sql"] = "8335d5bdf7a4738cdaf860d9c31e4957a1bee791bd3d370eed09df3cd4e823ae",
            ["002_phase_1_5_otp_security.sql"] = "6c0fdb56b6e212a6fc2cc8c49048f0fa81f8c1f53af63f885dd1b008f4c3ddbe",
            ["003_phase_4c2b_custom_css.rollback.sql"] = "e5dae4ef82904415be4645455fae48db8e78404fea764857b2e0a4234b8d8c82",
            ["003_phase_4c2b_custom_css.sql"] = "f05094aea03ba827c40a3c85c9c7a16f7a9b19e1b3846fb75b2e850934e85f7a"
        };
        var root = FindRepositoryRoot();

        foreach (var (fileName, checksum) in expected)
        {
            var bytes = ReadGitBlob(root, $"Docs/sql/{fileName}");
            Assert.Equal(checksum, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant());
        }
    }

    [Fact]
    public void RepositoryAttributes_PinMigrationAndLockFilesToLf()
    {
        var root = FindRepositoryRoot();
        var attributes = File.ReadAllText(Path.Combine(root, ".gitattributes"));
        Assert.Contains("* text=auto eol=lf", attributes, StringComparison.Ordinal);
        Assert.Contains("*.sql text eol=lf", attributes, StringComparison.Ordinal);
        Assert.Contains("*.json text eol=lf", attributes, StringComparison.Ordinal);
        Assert.Contains("packages.lock.json text eol=lf", attributes, StringComparison.Ordinal);

        var criticalFiles = new[]
        {
            "packages.lock.json",
            "tests/SecurityBaselineTests/packages.lock.json",
            "tools/CustomCssLegacyImport/packages.lock.json",
            "tools/CustomCssPilotQa/packages.lock.json",
            "tools/SectionContractRoleQa/packages.lock.json",
            "tools/SqlMigrationRunner/packages.lock.json",
            "Docs/sql/001_schema_contract_alignment.sql",
            "Docs/sql/002_phase_1_5_otp_security.sql",
            "Docs/sql/003_phase_4c2b_custom_css.rollback.sql",
            "Docs/sql/003_phase_4c2b_custom_css.sql"
        };
        foreach (var path in criticalFiles)
        {
            var result = RunGit(root, "check-attr", "text", "eol", "--", path);
            Assert.Contains(": text: set", result, StringComparison.Ordinal);
            Assert.Contains(": eol: lf", result, StringComparison.Ordinal);
        }
    }

    private static void AssertQaGuardDenied(
        string environment,
        string connection,
        string? flag,
        string hosts,
        string databases)
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            QaDatabaseMutationGuard.Authorize(environment, connection, flag, hosts, databases));
        Assert.StartsWith("QA_MUTATION_ABORT code=", error.Message);
        Assert.DoesNotContain("secret-value", error.Message);
        Assert.DoesNotContain("127.0.0.1", error.Message);
    }

    private static async Task<WebApplication> CreateHealthAppAsync(bool databaseHealthy)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddHealthChecks()
            .AddCheck(
                "database",
                () => databaseHealthy ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy(),
                tags: ["ready"]);
        var app = builder.Build();
        app.MapApplicationHealthEndpoints();
        await app.StartAsync();
        return app;
    }

    private static async Task<string?> ReadHealthStatusAsync(HttpResponseMessage response)
    {
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.GetProperty("status").GetString();
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "skpd-multi-tenant-api.csproj")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("API repository root tidak ditemukan.");
    }

    private static byte[] ReadGitBlob(string root, string path)
    {
        var startInfo = new System.Diagnostics.ProcessStartInfo("git")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var argument in new[] { "-C", root, "cat-file", "blob", $"HEAD:{path}" })
            startInfo.ArgumentList.Add(argument);
        using var process = System.Diagnostics.Process.Start(startInfo)
            ?? throw new InvalidOperationException("Git process gagal dimulai.");
        using var output = new MemoryStream();
        process.StandardOutput.BaseStream.CopyTo(output);
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"Git blob gagal dibaca: {error}");
        return output.ToArray();
    }

    private static string RunGit(string root, params string[] arguments)
    {
        var startInfo = new System.Diagnostics.ProcessStartInfo("git")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("-C");
        startInfo.ArgumentList.Add(root);
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);
        using var process = System.Diagnostics.Process.Start(startInfo)
            ?? throw new InvalidOperationException("Git process gagal dimulai.");
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"Git command gagal: {error}");
        return output;
    }

    private sealed class StubReadinessProbe : IDatabaseReadinessProbe
    {
        private readonly bool _result;
        private readonly Exception? _exception;

        public StubReadinessProbe(bool result) => _result = result;
        public StubReadinessProbe(Exception exception) => _exception = exception;

        public Task<bool> IsReadyAsync(CancellationToken cancellationToken = default) =>
            _exception is null ? Task.FromResult(_result) : Task.FromException<bool>(_exception);
    }
}
