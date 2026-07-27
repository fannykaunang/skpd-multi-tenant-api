using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace skpd_multi_tenant_api.Endpoints;

public static class HealthEndpoints
{
    private static readonly HealthCheckOptions LiveOptions = new()
    {
        Predicate = _ => false,
        AllowCachingResponses = false,
        ResponseWriter = WriteResponseAsync
    };

    private static readonly HealthCheckOptions ReadyOptions = new()
    {
        Predicate = registration => registration.Tags.Contains("ready"),
        AllowCachingResponses = false,
        ResponseWriter = WriteResponseAsync
    };

    public static IEndpointRouteBuilder MapApplicationHealthEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapHealthChecks("/health/live", LiveOptions);
        endpoints.MapHealthChecks("/health/ready", ReadyOptions);
        return endpoints;
    }

    private static Task WriteResponseAsync(HttpContext context, HealthReport report)
    {
        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        var body = report.Status == HealthStatus.Healthy
            ? "{\"status\":\"healthy\"}"
            : "{\"status\":\"unhealthy\"}";
        return context.Response.WriteAsync(body);
    }
}
