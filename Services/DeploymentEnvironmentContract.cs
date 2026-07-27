using DotNetEnv;

namespace skpd_multi_tenant_api.Services;

public enum DeploymentEnvironmentKind
{
    Development,
    QA,
    Staging,
    Production
}

public static class DeploymentEnvironmentContract
{
    public static string ResolveProcessEnvironment()
    {
        var value = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT")
                    ?? Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT")
                    ?? Environments.Production;
        Parse(value);
        return value;
    }

    public static DeploymentEnvironmentKind Parse(string value) => value switch
    {
        "Development" => DeploymentEnvironmentKind.Development,
        "QA" => DeploymentEnvironmentKind.QA,
        "Staging" => DeploymentEnvironmentKind.Staging,
        "Production" => DeploymentEnvironmentKind.Production,
        _ => throw new InvalidOperationException(
            "Environment backend harus Development, QA, Staging, atau Production.")
    };
}

public sealed record LocalEnvironmentLoadResult(bool Loaded, string SourceCategory);

public static class LocalEnvironmentBootstrap
{
    public static LocalEnvironmentLoadResult Load(
        string environmentName,
        string path,
        string? allowQaLocalEnvironment,
        Func<string, bool>? fileExists = null,
        Action<string>? loadFile = null)
    {
        var environment = DeploymentEnvironmentContract.Parse(environmentName);
        fileExists ??= File.Exists;
        loadFile ??= file => Env.Load(file);

        var canLoad = environment == DeploymentEnvironmentKind.Development;
        if (environment == DeploymentEnvironmentKind.QA)
            canLoad = ReadBooleanFlag(allowQaLocalEnvironment, "ALLOW_QA_LOCAL_ENV");

        if (!canLoad || !fileExists(path))
            return new LocalEnvironmentLoadResult(false, "os-environment");

        loadFile(path);
        return new LocalEnvironmentLoadResult(
            true,
            environment == DeploymentEnvironmentKind.QA ? "qa-local-file" : "development-local-file");
    }

    internal static bool ReadBooleanFlag(string? value, string name)
    {
        if (value is null) return false;
        if (value.Equals("true", StringComparison.OrdinalIgnoreCase)) return true;
        if (value.Equals("false", StringComparison.OrdinalIgnoreCase)) return false;
        throw new InvalidOperationException($"{name} harus bernilai true atau false.");
    }
}
