using skpd_multi_tenant_api.Services;

namespace skpd_multi_tenant_api.Endpoints;

public static class PublicSitemapEndpoints
{
    public static IEndpointRouteBuilder MapPublicSitemapEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/public/sitemap", async (
            string host,
            IPublicSitemapService service,
            ILoggerFactory loggerFactory,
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

            try
            {
                var sitemap = await service.GetByHostAsync(host, ct);
                return sitemap is null
                    ? Results.NotFound(new
                    {
                        status = "error",
                        message = $"Tenant untuk host '{host}' tidak ditemukan atau tidak aktif."
                    })
                    : Results.Ok(new
                    {
                        status = "success",
                        data = sitemap
                    });
            }
            catch (PublicSitemapRequiresIndexException ex)
            {
                var logger = loggerFactory.CreateLogger("PublicSitemapEndpoints");
                logger.LogWarning(
                    "Public sitemap for host {Host} requires sitemap index. Total URLs: {TotalUrls}.",
                    host,
                    ex.TotalUrls);

                return Results.Json(
                    new
                    {
                        status = "error",
                        code = "sitemap_requires_index",
                        message = "Jumlah URL sitemap melebihi batas single sitemap.",
                        totalUrls = ex.TotalUrls
                    },
                    statusCode: StatusCodes.Status422UnprocessableEntity);
            }
        })
        .WithTags("Public Sitemap")
        .RequireRateLimiting("PublicPolicy")
        .AllowAnonymous();

        return app;
    }
}
