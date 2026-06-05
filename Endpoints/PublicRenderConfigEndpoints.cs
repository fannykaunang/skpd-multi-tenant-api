using skpd_multi_tenant_api.Services;

namespace skpd_multi_tenant_api.Endpoints;

public static class PublicRenderConfigEndpoints
{
    public static IEndpointRouteBuilder MapPublicRenderConfigEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/public/render-config", async (
            string host,
            IPublicRenderConfigService service,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(host))
            {
                return Results.BadRequest(new
                {
                    status = "error",
                    message = "Parameter 'host' wajib diisi."
                });
            }

            var config = await service.GetByHostAsync(host, ct);
            return config is null
                ? Results.NotFound(new
                {
                    status = "error",
                    message = $"Tenant untuk host '{host}' tidak ditemukan atau tidak aktif."
                })
                : Results.Ok(new
                {
                    status = "success",
                    data = config
                });
        })
        .WithTags("Public Render Config")
        .RequireRateLimiting("PublicPolicy")
        .AllowAnonymous();

        return app;
    }
}
