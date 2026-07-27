using System.Security.Cryptography;
using System.Text;
using MySqlConnector;

namespace skpd_multi_tenant_api.Services;

public sealed record QaDatabaseMutationAuthorization(string SafeDatabaseLabel);

public static class QaDatabaseMutationGuard
{
    public static QaDatabaseMutationAuthorization Authorize(
        string environmentName,
        string connectionString,
        string? explicitFlag,
        string? allowedHosts,
        string? allowedDatabaseNames)
    {
        var environment = DeploymentEnvironmentContract.Parse(environmentName);
        if (environment is not DeploymentEnvironmentKind.Development and not DeploymentEnvironmentKind.QA)
            throw Abort("environment_not_allowed");
        if (!string.Equals(explicitFlag, "true", StringComparison.OrdinalIgnoreCase))
            throw Abort("explicit_flag_required");

        var builder = new MySqlConnectionStringBuilder(connectionString);
        var host = builder.Server.Trim().TrimEnd('.').ToLowerInvariant();
        var hostAndPort = $"{host}:{builder.Port}";
        var database = builder.Database.Trim();
        if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(database))
            throw Abort("database_target_invalid");

        var allowedHostSet = ParseAllowlist(allowedHosts);
        var allowedDatabaseSet = ParseAllowlist(allowedDatabaseNames);
        if (!allowedHostSet.Contains(hostAndPort) || !allowedDatabaseSet.Contains(database))
            throw Abort("database_not_allowlisted");

        return new QaDatabaseMutationAuthorization(CreateSafeLabel(builder));
    }

    public static string CreateSafeLabel(string connectionString) =>
        CreateSafeLabel(new MySqlConnectionStringBuilder(connectionString));

    private static string CreateSafeLabel(MySqlConnectionStringBuilder builder)
    {
        var target = $"{builder.Server.Trim().TrimEnd('.').ToLowerInvariant()}:{builder.Port}|{builder.Database.Trim()}";
        var fingerprint = SHA256.HashData(Encoding.UTF8.GetBytes(target));
        return $"qa-db:{Convert.ToHexString(fingerprint)[..12].ToLowerInvariant()}";
    }

    private static HashSet<string> ParseAllowlist(string? value) =>
        (value ?? string.Empty)
        .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static InvalidOperationException Abort(string code) =>
        new($"QA_MUTATION_ABORT code={code}");
}
