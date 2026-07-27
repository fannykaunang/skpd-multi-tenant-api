using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using skpd_multi_tenant_api.Models;
using skpd_multi_tenant_api.Services;

namespace skpd_multi_tenant_api.Endpoints;

public static class SkpdEndpoints
{
    public static IEndpointRouteBuilder MapSkpdEndpoints(this IEndpointRouteBuilder app)
    {
        // ── Endpoint publik (tanpa auth) ──────────────────────────────────────
        // Dipanggil oleh Next.js server-side (layout/page tenant publik).
        // Tidak memerlukan login — hanya mengembalikan data SKPD yang aktif.
        var publicGroup = app.MapGroup("/api/v1/skpd")
            .WithTags("SKPD")
            .RequireRateLimiting("PublicPolicy");

        publicGroup.MapGet("/by-domain", async (
            string domain,
            ISkpdService service,
            IMediaUrlPolicy mediaUrlPolicy,
            CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(domain))
                return Results.BadRequest(new
                {
                    status = "error",
                    message = "Parameter 'domain' wajib diisi."
                });

            if (!HostNormalizer.TryNormalize(domain, out var normalizedDomain))
                return Results.BadRequest(new
                {
                    status = "error",
                    message = "Domain tidak valid."
                });

            var skpd = await service.GetByDomainAsync(normalizedDomain, cancellationToken);
            if (skpd is not null)
                skpd.LogoUrl = mediaUrlPolicy.ResolvePublicMediaUrl(skpd.LogoUrl);
            return skpd is null
                ? Results.NotFound(new
                {
                    status = "error",
                    message = $"SKPD dengan domain '{domain}' tidak ditemukan atau tidak aktif."
                })
                : Results.Ok(new
                {
                    status = "success",
                    data = skpd
                });
        });

        // ── Endpoint terproteksi (perlu login) ────────────────────────────────
        var group = app.MapGroup("/api/v1/skpd")
            .WithTags("SKPD")
            .RequireAuthorization();

        group.MapGet("/", async (ISkpdService service, CancellationToken cancellationToken) =>
            Results.Ok(await service.GetAllAsync(cancellationToken)));

        group.MapGet("/{id:int}", async (int id, ISkpdService service, CancellationToken cancellationToken) =>
        {
            var item = await service.GetByIdAsync(id, cancellationToken);
            return item is null ? Results.NotFound() : Results.Ok(item);
        });

        group.MapPost("/", async (
            [FromBody] CreateSkpdRequest request,
            ClaimsPrincipal user,
            HttpContext httpContext,
            ISkpdService service,
            IAuditService auditService,
            CancellationToken cancellationToken) =>
        {
            if (!TryNormalizeOptionalDomain(request.Domain, out var normalizedDomain))
                return Results.BadRequest(new { status = "error", message = "Domain tidak valid." });
            request.Domain = normalizedDomain;

            Skpd created;
            try
            {
                created = await service.CreateAsync(request, cancellationToken);
            }
            catch (MediaValidationException ex)
            {
                return Results.BadRequest(new { status = "error", code = ex.Code, message = ex.Message });
            }
            await auditService.LogAsync(user, httpContext,
                "CREATE_SKPD", "skpd.create", "skpd", created.Id,
                "success", "created", oldData: null, newData: created, cancellationToken);
            return Results.Created($"/api/v1/skpd/{created.Id}", new
            {
                status = "success",
                message = "SKPD berhasil dibuat",
                data = created
            });
        }).RequireAuthorization("CanCreateSkpd");

        group.MapPut("/{id:int}", async (
            int id,
            [FromBody] UpdateSkpdRequest request,
            ClaimsPrincipal user,
            HttpContext httpContext,
            ISkpdService service,
            IAuditService auditService,
            IPublicRenderConfigInvalidator renderConfigInvalidator,
            CancellationToken cancellationToken) =>
        {
            if (!TryNormalizeOptionalDomain(request.Domain, out var normalizedDomain))
                return Results.BadRequest(new { status = "error", message = "Domain tidak valid." });
            request.Domain = normalizedDomain;

            var existing = await service.GetByIdAsync(id, cancellationToken);
            if (existing is null)
                return Results.NotFound(new { status = "error", message = "SKPD tidak ditemukan" });

            bool updated;
            try
            {
                updated = await service.UpdateAsync(id, request, cancellationToken);
            }
            catch (MediaValidationException ex)
            {
                return Results.BadRequest(new { status = "error", code = ex.Code, message = ex.Message });
            }
            if (!updated)
                return Results.NotFound(new { status = "error", message = "SKPD tidak ditemukan" });

            await auditService.LogAsync(user, httpContext,
                "UPDATE_SKPD", "skpd.update", "skpd", id,
                "success", "updated", oldData: existing, newData: request, cancellationToken);
            await renderConfigInvalidator.InvalidateSkpdAsync(id, cancellationToken);
            return Results.Ok(new
            {
                status = "success",
                message = "SKPD berhasil diperbarui",
                data = new { id }
            });
        }).RequireAuthorization("CanEditSkpd");

        group.MapDelete("/{id:int}", async (
            int id,
            ClaimsPrincipal user,
            HttpContext httpContext,
            ISkpdService service,
            IAuditService auditService,
            IPublicRenderConfigInvalidator renderConfigInvalidator,
            CancellationToken cancellationToken) =>
        {
            var existing = await service.GetByIdAsync(id, cancellationToken);
            if (existing is null)
                return Results.NotFound(new { status = "error", message = "SKPD tidak ditemukan" });

            var deleted = await service.DeleteAsync(id, cancellationToken);
            if (!deleted)
                return Results.NotFound(new { status = "error", message = "SKPD tidak ditemukan" });

            await auditService.LogAsync(user, httpContext,
                "DELETE_SKPD", "skpd.delete", "skpd", id,
                "success", "deleted", oldData: existing, newData: null, cancellationToken);
            await renderConfigInvalidator.InvalidateSkpdAsync(id, cancellationToken);
            return Results.Ok(new
            {
                status = "success",
                message = "SKPD berhasil dihapus",
                data = new { id }
            });
        }).RequireAuthorization("CanDeleteSkpd");

        return app;
    }

    private static bool TryNormalizeOptionalDomain(string? domain, out string? normalizedDomain)
    {
        normalizedDomain = null;
        if (string.IsNullOrWhiteSpace(domain))
            return true;

        if (!HostNormalizer.TryNormalize(domain, out var normalized))
            return false;

        normalizedDomain = normalized;
        return true;
    }
}
