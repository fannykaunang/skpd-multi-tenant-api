using Microsoft.Extensions.Configuration;

namespace skpd_multi_tenant_api.Services;

public sealed record DeploymentSafetyResult(IReadOnlyList<string> DisabledFlags);

public static class DeploymentSafetyValidator
{
    public static DeploymentSafetyResult Validate(string environmentName, IConfiguration configuration)
    {
        var environment = DeploymentEnvironmentContract.Parse(environmentName);
        var strictEnvironment = environment is DeploymentEnvironmentKind.Staging or DeploymentEnvironmentKind.Production;
        var disabled = new List<string>();

        CheckBoolean(configuration, "ALLOW_QA_DATABASE_MUTATION", strictEnvironment, disabled);
        CheckBoolean(configuration, "ALLOW_QA_LOCAL_ENV", strictEnvironment, disabled);
        CheckBoolean(configuration, "ALLOW_CUSTOM_CSS_LEGACY_IMPORT", strictEnvironment, disabled);
        CheckBinary(configuration, "SKPD_QA_API_REWRITE", strictEnvironment, disabled);
        CheckBoolean(
            configuration,
            "TenantResolution:AllowDevelopmentSlugFallback",
            strictEnvironment,
            disabled,
            "TenantResolution__AllowDevelopmentSlugFallback");

        if (environment == DeploymentEnvironmentKind.Production)
            CheckBoolean(configuration, "Smtp:DisableSend", true, disabled, "Smtp__DisableSend");

        if (strictEnvironment)
        {
            var customCssFlags = configuration.AsEnumerable()
                .Where(item => item.Key.StartsWith("CUSTOM_CSS_", StringComparison.OrdinalIgnoreCase)
                               && !string.IsNullOrWhiteSpace(item.Value))
                .Select(item => item.Key)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (customCssFlags.Length > 0)
            {
                throw new InvalidOperationException(
                    $"Deployment safety validation menolak flag: {string.Join(", ", customCssFlags)}.");
            }
        }

        return new DeploymentSafetyResult(disabled);
    }

    private static void CheckBoolean(
        IConfiguration configuration,
        string key,
        bool mustBeDisabled,
        ICollection<string> disabled,
        string? displayName = null)
    {
        var value = configuration[key];
        var name = displayName ?? key;
        if (value is null)
        {
            disabled.Add(name);
            return;
        }

        var enabled = LocalEnvironmentBootstrap.ReadBooleanFlag(value, name);
        if (enabled && mustBeDisabled)
            throw new InvalidOperationException($"Deployment safety validation menolak flag: {name}.");
        if (!enabled) disabled.Add(name);
    }

    private static void CheckBinary(
        IConfiguration configuration,
        string key,
        bool mustBeDisabled,
        ICollection<string> disabled)
    {
        var value = configuration[key];
        if (value is null or "0")
        {
            disabled.Add(key);
            return;
        }
        if (value != "1")
            throw new InvalidOperationException($"{key} harus bernilai 0 atau 1.");
        if (mustBeDisabled)
            throw new InvalidOperationException($"Deployment safety validation menolak flag: {key}.");
    }
}

public static class OpenApiPolicy
{
    public static bool Resolve(string environmentName, bool? configuredEnabled)
    {
        var environment = DeploymentEnvironmentContract.Parse(environmentName);
        if (environment == DeploymentEnvironmentKind.Production)
        {
            if (configuredEnabled == true)
                throw new InvalidOperationException("OpenApi__Enabled tidak boleh true pada Production.");
            return false;
        }

        return configuredEnabled
               ?? environment is DeploymentEnvironmentKind.Development or DeploymentEnvironmentKind.QA;
    }
}
