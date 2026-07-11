using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using skpd_multi_tenant_api.Extensions;
using skpd_multi_tenant_api.Models;
using skpd_multi_tenant_api.Services;

namespace skpd_multi_tenant_api.Endpoints;

public static class SkpdSectionsEndpoints
{
    public static IEndpointRouteBuilder MapSkpdSectionsEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/skpd-sections")
            .WithTags("SKPD Sections")
            .RequireAuthorization("CanManageSkpdSections");

        group.MapGet("/", async (
            int? skpdId,
            ClaimsPrincipal user,
            ISkpdSectionsService service,
            CancellationToken ct) =>
        {
            var effectiveSkpdId = ResolveEffectiveSkpdId(user, skpdId);
            if (!effectiveSkpdId.HasValue)
                return Results.Forbid();

            var items = await service.GetAllAsync(effectiveSkpdId.Value, ct);
            return Results.Ok(new { status = "success", data = items });
        });

        group.MapPost("/", async (
            [FromBody] CreateSkpdSectionRequest request,
            ClaimsPrincipal user,
            HttpContext httpContext,
            ISkpdSectionsService service,
            IAuditService auditService,
            IPublicRenderConfigInvalidator renderConfigInvalidator,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(request.SectionCode))
                return Results.BadRequest(new { message = "sectionCode wajib diisi." });

            var effectiveSkpdId = ResolveEffectiveSkpdId(user, request.SkpdId);
            if (!effectiveSkpdId.HasValue)
                return Results.Forbid();

            request.SectionCode = request.SectionCode.Trim();
            SkpdSection created;
            try
            {
                created = await service.CreateAsync(effectiveSkpdId.Value, request, ct);
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { status = "error", message = ex.Message });
            }

            await auditService.LogAsync(user, httpContext,
                "CREATE_SKPD_SECTION", "skpd.sections.create", "skpd_sections", created.Id,
                "success", "created", oldData: null, newData: created, ct: ct);
            await renderConfigInvalidator.InvalidateSkpdAsync(effectiveSkpdId.Value, ct);

            return Results.Created($"/api/v1/skpd-sections/{created.Id}", new
            {
                status = "success",
                message = "Section berhasil dibuat.",
                data = created
            });
        });

        group.MapGet("/{id:int}", async (
            int id,
            ClaimsPrincipal user,
            ISkpdSectionsService service,
            CancellationToken ct) =>
        {
            var item = await service.GetByIdAsync(id, ct);
            if (item is null)
                return Results.NotFound(new { message = "Section tidak ditemukan." });

            if (!CanAccessSkpd(user, item.SkpdId))
                return Results.Forbid();

            return Results.Ok(new { status = "success", data = item });
        });

        group.MapPut("/{id:int}", async (
            int id,
            [FromBody] UpdateSkpdSectionRequest request,
            ClaimsPrincipal user,
            HttpContext httpContext,
            ISkpdSectionsService service,
            IAuditService auditService,
            IPublicRenderConfigInvalidator renderConfigInvalidator,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(request.SectionCode))
                return Results.BadRequest(new { message = "sectionCode wajib diisi." });

            var existing = await service.GetByIdAsync(id, ct);
            if (existing is null)
                return Results.NotFound(new { message = "Section tidak ditemukan." });

            if (!CanAccessSkpd(user, existing.SkpdId))
                return Results.Forbid();

            request.SectionCode = request.SectionCode.Trim();
            bool updated;
            try
            {
                updated = await service.UpdateAsync(id, request, ct);
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { status = "error", message = ex.Message });
            }
            if (!updated)
                return Results.NotFound(new { message = "Section tidak ditemukan." });

            var newData = await service.GetByIdAsync(id, ct);
            await auditService.LogAsync(user, httpContext,
                "UPDATE_SKPD_SECTION", "skpd.sections.update", "skpd_sections", id,
                "success", "updated", oldData: existing, newData: newData, ct: ct);
            await renderConfigInvalidator.InvalidateSkpdAsync(existing.SkpdId, ct);

            return Results.Ok(new { status = "success", message = "Section berhasil diperbarui." });
        });

        group.MapDelete("/{id:int}", async (
            int id,
            ClaimsPrincipal user,
            HttpContext httpContext,
            ISkpdSectionsService service,
            IAuditService auditService,
            IPublicRenderConfigInvalidator renderConfigInvalidator,
            CancellationToken ct) =>
        {
            var existing = await service.GetByIdAsync(id, ct);
            if (existing is null)
                return Results.NotFound(new { message = "Section tidak ditemukan." });

            if (!CanAccessSkpd(user, existing.SkpdId))
                return Results.Forbid();

            var deleted = await service.DeleteAsync(id, ct);
            if (!deleted)
                return Results.NotFound(new { message = "Section tidak ditemukan." });

            await auditService.LogAsync(user, httpContext,
                "DELETE_SKPD_SECTION", "skpd.sections.delete", "skpd_sections", id,
                "success", "deleted", oldData: existing, newData: null, ct: ct);
            await renderConfigInvalidator.InvalidateSkpdAsync(existing.SkpdId, ct);

            return Results.Ok(new { status = "success", message = "Section berhasil dihapus." });
        });

        // Drag-drop reorder
        group.MapPut("/reorder", async (
            [FromBody] ReorderSkpdSectionsRequest request,
            int? skpdId,
            ClaimsPrincipal user,
            HttpContext httpContext,
            ISkpdSectionsService service,
            IAuditService auditService,
            IPublicRenderConfigInvalidator renderConfigInvalidator,
            CancellationToken ct) =>
        {
            if (request.SectionIds.Count == 0)
                return Results.BadRequest(new { message = "sectionIds tidak boleh kosong." });

            var effectiveSkpdId = ResolveEffectiveSkpdId(user, skpdId);
            if (!effectiveSkpdId.HasValue)
                return Results.Forbid();

            var ok = await service.ReorderAsync(effectiveSkpdId.Value, request.SectionIds, ct);
            if (!ok)
                return Results.BadRequest(new { message = "Sebagian section tidak valid untuk SKPD ini." });

            await auditService.LogAsync(user, httpContext,
                "REORDER_SKPD_SECTIONS", "skpd.sections.reorder", "skpd_sections", null,
                "success", "reordered", oldData: null, newData: new { effectiveSkpdId, request.SectionIds }, ct: ct);
            await renderConfigInvalidator.InvalidateSkpdAsync(effectiveSkpdId.Value, ct);

            return Results.Ok(new { status = "success", message = "Urutan section berhasil diperbarui." });
        });

        // ─── Public (tenant-facing, no auth) ────────────────────────

        // GET enabled sections by skpdId (untuk tampilan tenant publik)
        app.MapGet("/api/v1/skpd-sections/public", async (
            string host,
            ITenantResolver tenantResolver,
            ISkpdSectionsService service,
            CancellationToken ct) =>
        {
            var skpdId = await tenantResolver.ResolveSkpdIdByHostAsync(host, ct);
            if (!skpdId.HasValue)
                return Results.NotFound();

            var items = await service.GetAllAsync(skpdId.Value, ct);
            var enabled = items
                .Where(s => s.IsEnabled)
                .OrderBy(s => s.SortOrder)
                .ThenBy(s => s.Id)
                .ToList();
            return Results.Ok(enabled);
        })
        .WithTags("SKPD Sections")
        .RequireRateLimiting("PublicPolicy")
        .AllowAnonymous();

        return app;
    }

    private static int? ResolveEffectiveSkpdId(ClaimsPrincipal user, int? requestedSkpdId)
    {
        if (user.IsSuperAdmin())
            return requestedSkpdId;

        return user.GetSkpdId();
    }

    private static bool CanAccessSkpd(ClaimsPrincipal user, int skpdId)
    {
        if (user.IsSuperAdmin()) return true;
        return user.GetSkpdId() == skpdId;
    }
}
