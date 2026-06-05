using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using skpd_multi_tenant_api.Models;
using skpd_multi_tenant_api.Services;

namespace skpd_multi_tenant_api.Endpoints;

public static class SectionDefinitionEndpoints
{
    public static IEndpointRouteBuilder MapSectionDefinitionEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/section-definitions")
            .WithTags("Section Definitions");

        group.MapGet("/", async (
            bool? activeOnly,
            ISectionDefinitionService service,
            CancellationToken ct) =>
        {
            var items = await service.GetAllAsync(activeOnly == true, ct);
            return Results.Ok(new { status = "success", data = items });
        }).RequireAuthorization("CanViewSectionDefinitions");

        group.MapGet("/{id:int}", async (
            int id,
            ISectionDefinitionService service,
            CancellationToken ct) =>
        {
            var item = await service.GetByIdAsync(id, ct);
            return item is null
                ? Results.NotFound(new { status = "error", message = "Definisi section tidak ditemukan." })
                : Results.Ok(new { status = "success", data = item });
        }).RequireAuthorization("CanViewSectionDefinitions");

        group.MapGet("/{id:int}/usage", async (
            int id,
            ISectionDefinitionService service,
            CancellationToken ct) =>
        {
            var usage = await service.GetUsageAsync(id, ct);
            return usage is null
                ? Results.NotFound(new { status = "error", message = "Definisi section tidak ditemukan." })
                : Results.Ok(new { status = "success", data = usage });
        }).RequireAuthorization("CanViewSectionDefinitions");

        group.MapPost("/", async (
            [FromBody] CreateSectionDefinitionRequest request,
            ClaimsPrincipal user,
            HttpContext httpContext,
            ISectionDefinitionService service,
            IAuditService auditService,
            IPublicRenderConfigInvalidator renderConfigInvalidator,
            CancellationToken ct) =>
        {
            try
            {
                var created = await service.CreateAsync(request, ct);
                await auditService.LogAsync(user, httpContext,
                    "CREATE_SECTION_DEFINITION", "section_definitions.create", "section_definitions", created.Id,
                    "success", "created", oldData: null, newData: created, ct: ct);
                await renderConfigInvalidator.InvalidateSectionDefinitionAsync(created.SectionCode, ct);

                return Results.Created($"/api/v1/section-definitions/{created.Id}", new
                {
                    status = "success",
                    message = "Definisi section berhasil dibuat.",
                    data = created
                });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { status = "error", message = ex.Message });
            }
        }).RequireAuthorization("CanManageSectionDefinitions");

        group.MapPut("/{id:int}", async (
            int id,
            [FromBody] UpdateSectionDefinitionRequest request,
            ClaimsPrincipal user,
            HttpContext httpContext,
            ISectionDefinitionService service,
            IAuditService auditService,
            IPublicRenderConfigInvalidator renderConfigInvalidator,
            CancellationToken ct) =>
        {
            try
            {
                var oldData = await service.GetByIdAsync(id, ct);
                if (oldData is null)
                    return Results.NotFound(new { status = "error", message = "Definisi section tidak ditemukan." });

                if (oldData.IsActive && !request.IsActive)
                {
                    var usage = await service.GetUsageAsync(id, ct);
                    if (usage is null)
                        return Results.NotFound(new { status = "error", message = "Definisi section tidak ditemukan." });
                    if (usage.IsUsed)
                    {
                        return Results.BadRequest(new
                        {
                            status = "error",
                            message = SectionDefinitionService.BuildDeactivationBlockedMessage(
                                usage.SectionCode,
                                usage.TemplateSectionCount,
                                usage.SkpdSectionCount),
                            data = usage
                        });
                    }
                }

                var updated = await service.UpdateAsync(id, request, ct);
                if (updated is null)
                    return Results.NotFound(new { status = "error", message = "Definisi section tidak ditemukan." });

                await auditService.LogAsync(user, httpContext,
                    "UPDATE_SECTION_DEFINITION", "section_definitions.update", "section_definitions", id,
                    "success", "updated", oldData: oldData, newData: updated, ct: ct);
                await renderConfigInvalidator.InvalidateSectionDefinitionAsync(oldData.SectionCode, ct);
                await renderConfigInvalidator.InvalidateSectionDefinitionAsync(updated.SectionCode, ct);

                return Results.Ok(new
                {
                    status = "success",
                    message = "Definisi section berhasil diperbarui.",
                    data = updated
                });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { status = "error", message = ex.Message });
            }
        }).RequireAuthorization("CanManageSectionDefinitions");

        group.MapDelete("/{id:int}", async (
            int id,
            ClaimsPrincipal user,
            HttpContext httpContext,
            ISectionDefinitionService service,
            IAuditService auditService,
            IPublicRenderConfigInvalidator renderConfigInvalidator,
            CancellationToken ct) =>
        {
            var oldData = await service.GetByIdAsync(id, ct);
            if (oldData is null)
                return Results.NotFound(new { status = "error", message = "Definisi section tidak ditemukan." });

            var usage = await service.GetUsageAsync(id, ct);
            if (usage is null)
                return Results.NotFound(new { status = "error", message = "Definisi section tidak ditemukan." });
            if (usage.IsUsed)
            {
                return Results.BadRequest(new
                {
                    status = "error",
                    message = SectionDefinitionService.BuildDeactivationBlockedMessage(
                        usage.SectionCode,
                        usage.TemplateSectionCount,
                        usage.SkpdSectionCount),
                    data = usage
                });
            }

            bool ok;
            try
            {
                ok = await service.DeactivateAsync(id, ct);
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { status = "error", message = ex.Message });
            }
            if (!ok)
                return Results.NotFound(new { status = "error", message = "Definisi section tidak ditemukan." });

            await auditService.LogAsync(user, httpContext,
                "DEACTIVATE_SECTION_DEFINITION", "section_definitions.deactivate", "section_definitions", id,
                "success", "deactivated", oldData: oldData, newData: new { id, isActive = false }, ct: ct);
            await renderConfigInvalidator.InvalidateSectionDefinitionAsync(oldData.SectionCode, ct);

            return Results.Ok(new
            {
                status = "success",
                message = "Definisi section berhasil dinonaktifkan."
            });
        }).RequireAuthorization("CanManageSectionDefinitions");

        return app;
    }
}
