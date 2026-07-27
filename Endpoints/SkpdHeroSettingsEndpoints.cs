using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using skpd_multi_tenant_api.Extensions;
using skpd_multi_tenant_api.Models;
using skpd_multi_tenant_api.Services;

namespace skpd_multi_tenant_api.Endpoints;

public static class SkpdHeroSettingsEndpoints
{
    public static IEndpointRouteBuilder MapSkpdHeroSettingsEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/skpd-hero-settings")
            .WithTags("SKPD Hero Settings")
            .RequireAuthorization("CanManageSkpdHero");

        // ─── Hero Settings ──────────────────────────────────────────

        group.MapGet("/", async (
            int? skpdId,
            ClaimsPrincipal user,
            ISkpdHeroSettingsService service,
            CancellationToken ct) =>
        {
            if (user.IsSuperAdmin() && !skpdId.HasValue)
                return Results.BadRequest(new { message = "SuperAdmin wajib mengirim skpdId." });

            var effectiveSkpdId = ResolveEffectiveSkpdId(user, skpdId);
            if (!effectiveSkpdId.HasValue)
                return Results.Forbid();

            var item = await service.GetBySkpdIdAsync(effectiveSkpdId.Value, ct);

            if (item is null)
            {
                return Results.Ok(new SkpdHeroSettings
                {
                    Id = 0,
                    SkpdId = effectiveSkpdId.Value,
                    HeroType = "image",
                    OverlayOpacity = 0.50m,
                    Height = "500px",
                    IsActive = true,
                });
            }

            return Results.Ok(item);
        });

        group.MapPut("/", async (
            [FromBody] UpsertSkpdHeroSettingsRequest request,
            ClaimsPrincipal user,
            HttpContext httpContext,
            ISkpdHeroSettingsService service,
            IAuditService auditService,
            IPublicRenderConfigInvalidator renderConfigInvalidator,
            CancellationToken ct) =>
        {
            if (user.IsSuperAdmin() && !request.SkpdId.HasValue)
                return Results.BadRequest(new { message = "SuperAdmin wajib mengirim skpdId." });

            var effectiveSkpdId = ResolveEffectiveSkpdId(user, request.SkpdId);
            if (!effectiveSkpdId.HasValue)
                return Results.Forbid();

            var heroType = (request.HeroType ?? string.Empty).Trim().ToLowerInvariant();
            if (heroType is not ("image" or "slider" or "video"))
                return Results.BadRequest(new { message = "heroType harus bernilai: image, slider, atau video." });

            if (request.OverlayOpacity < 0m || request.OverlayOpacity > 1m)
                return Results.BadRequest(new { message = "overlayOpacity harus di antara 0.00 sampai 1.00." });

            request.HeroType = heroType;

            var oldData = await service.GetBySkpdIdAsync(effectiveSkpdId.Value, ct);
            SkpdHeroSettings updated;
            try
            {
                updated = await service.UpsertAsync(effectiveSkpdId.Value, request, ct);
            }
            catch (MediaValidationException ex)
            {
                return Results.BadRequest(new { status = "error", code = ex.Code, message = ex.Message });
            }

            await auditService.LogAsync(user, httpContext,
                "UPSERT_SKPD_HERO_SETTINGS", "skpd.hero_settings.upsert", "skpd_hero_settings", updated.Id,
                "success", "updated", oldData: oldData, newData: updated, ct: ct);
            await renderConfigInvalidator.InvalidateSkpdAsync(effectiveSkpdId.Value, ct);

            return Results.Ok(new
            {
                status = "success",
                message = "Pengaturan hero SKPD berhasil disimpan.",
                data = updated
            });
        });

        // ─── Public (tenant-facing, no auth) ────────────────────────

        // Deprecated compatibility endpoint. Canonical public hero data is
        // GET /api/v1/public/render-config?host={exact-host}.
        app.MapGet("/api/v1/skpd-hero-settings/public", async (
            string host,
            ITenantResolver tenantResolver,
            ISkpdHeroSettingsService service,
            CancellationToken ct) =>
        {
            var skpdId = await tenantResolver.ResolveSkpdIdByHostAsync(host, ct);
            if (!skpdId.HasValue)
                return Results.NotFound();

            var settings = await service.GetPublicBySkpdIdAsync(skpdId.Value, ct);
            if (settings is null)
                return Results.NotFound();

            return Results.Ok(settings);
        })
        .WithTags("SKPD Hero Settings")
        .RequireRateLimiting("PublicPolicy")
        .AllowAnonymous();

        // ─── Slides ─────────────────────────────────────────────────

        group.MapGet("/slides", async (
            int heroSettingId,
            ClaimsPrincipal user,
            ISkpdHeroSettingsService service,
            CancellationToken ct) =>
        {
            var skpdId = await service.GetHeroSkpdIdAsync(heroSettingId, ct);
            if (!skpdId.HasValue)
                return Results.NotFound();
            if (!user.CanAccessSkpd(skpdId.Value))
                return Results.Forbid();

            var slides = await service.GetSlidesByHeroIdAsync(heroSettingId, ct);
            return Results.Ok(slides);
        });

        group.MapPost("/slides", async (
            [FromBody] UpsertSkpdHeroSlideRequest request,
            ClaimsPrincipal user,
            HttpContext httpContext,
            ISkpdHeroSettingsService service,
            IAuditService auditService,
            IPublicRenderConfigInvalidator renderConfigInvalidator,
            CancellationToken ct) =>
        {
            var skpdId = await service.GetHeroSkpdIdAsync(request.HeroSettingId, ct);
            if (!skpdId.HasValue)
                return Results.NotFound(new { message = "Hero setting tidak ditemukan." });
            if (!user.CanAccessSkpd(skpdId.Value))
                return Results.Forbid();

            var textAlign = (request.TextAlign ?? string.Empty).Trim().ToLowerInvariant();
            if (textAlign is not ("middle-left" or "middle-center" or "middle-right"
                               or "bottom-left" or "bottom-center" or "bottom-right"))
                return Results.BadRequest(new { message = "textAlign harus bernilai: middle-left, middle-center, middle-right, bottom-left, bottom-center, atau bottom-right." });
            request.TextAlign = textAlign;

            SkpdHeroSlide slide;
            try
            {
                slide = await service.CreateSlideAsync(request, ct);
            }
            catch (MediaValidationException ex)
            {
                return Results.BadRequest(new { status = "error", code = ex.Code, message = ex.Message });
            }

            await auditService.LogAsync(user, httpContext,
                "CREATE_HERO_SLIDE", "skpd.hero_slide.create", "skpd_hero_slides", slide.Id,
                "success", "created", newData: slide, ct: ct);
            await renderConfigInvalidator.InvalidateHeroSettingAsync(slide.HeroSettingId, ct);

            return Results.Ok(new
            {
                status = "success",
                message = "Slide berhasil ditambahkan.",
                data = slide
            });
        });

        group.MapPut("/slides/{id:int}", async (
            int id,
            [FromBody] UpsertSkpdHeroSlideRequest request,
            ClaimsPrincipal user,
            HttpContext httpContext,
            ISkpdHeroSettingsService service,
            IAuditService auditService,
            IPublicRenderConfigInvalidator renderConfigInvalidator,
            CancellationToken ct) =>
        {
            var ownerSkpdId = await service.GetSlideSkpdIdAsync(id, ct);
            if (!ownerSkpdId.HasValue)
                return Results.NotFound();
            if (!user.CanAccessSkpd(ownerSkpdId.Value))
                return Results.Forbid();

            var textAlign = (request.TextAlign ?? string.Empty).Trim().ToLowerInvariant();
            if (textAlign is not ("middle-left" or "middle-center" or "middle-right"
                               or "bottom-left" or "bottom-center" or "bottom-right"))
                return Results.BadRequest(new { message = "textAlign harus bernilai: middle-left, middle-center, middle-right, bottom-left, bottom-center, atau bottom-right." });
            request.TextAlign = textAlign;

            var oldSlide = await service.GetSlideByIdAsync(id, ct);
            if (oldSlide is null)
                return Results.NotFound();
            if (request.HeroSettingId != oldSlide.HeroSettingId)
                return Results.BadRequest(new { message = "Hero setting slide tidak boleh dipindahkan." });

            SkpdHeroSlide? updated;
            try
            {
                updated = await service.UpdateSlideAsync(id, request, ct);
            }
            catch (MediaValidationException ex)
            {
                return Results.BadRequest(new { status = "error", code = ex.Code, message = ex.Message });
            }

            await auditService.LogAsync(user, httpContext,
                "UPDATE_HERO_SLIDE", "skpd.hero_slide.update", "skpd_hero_slides", id,
                "success", "updated", oldData: oldSlide, newData: updated, ct: ct);
            await renderConfigInvalidator.InvalidateHeroSettingAsync(oldSlide.HeroSettingId, ct);

            return Results.Ok(new
            {
                status = "success",
                message = "Slide berhasil diperbarui.",
                data = updated
            });
        });

        group.MapDelete("/slides/{id:int}", async (
            int id,
            ClaimsPrincipal user,
            HttpContext httpContext,
            ISkpdHeroSettingsService service,
            IAuditService auditService,
            IPublicRenderConfigInvalidator renderConfigInvalidator,
            CancellationToken ct) =>
        {
            var ownerSkpdId = await service.GetSlideSkpdIdAsync(id, ct);
            if (!ownerSkpdId.HasValue)
                return Results.NotFound();
            if (!user.CanAccessSkpd(ownerSkpdId.Value))
                return Results.Forbid();

            var old = await service.GetSlideByIdAsync(id, ct);
            if (old is null)
                return Results.NotFound();

            await service.DeleteSlideAsync(id, ct);

            await auditService.LogAsync(user, httpContext,
                "DELETE_HERO_SLIDE", "skpd.hero_slide.delete", "skpd_hero_slides", id,
                "success", "deleted", oldData: old, ct: ct);
            await renderConfigInvalidator.InvalidateHeroSettingAsync(old.HeroSettingId, ct);

            return Results.NoContent();
        });

        group.MapPut("/slides/reorder", async (
            [FromBody] ReorderSlidesRequest request,
            [FromQuery] int heroSettingId,
            ClaimsPrincipal user,
            HttpContext httpContext,
            ISkpdHeroSettingsService service,
            IAuditService auditService,
            IPublicRenderConfigInvalidator renderConfigInvalidator,
            CancellationToken ct) =>
        {
            var ownerSkpdId = await service.GetHeroSkpdIdAsync(heroSettingId, ct);
            if (!ownerSkpdId.HasValue)
                return Results.NotFound();
            if (!user.CanAccessSkpd(ownerSkpdId.Value))
                return Results.Forbid();

            await service.ReorderSlidesAsync(heroSettingId, request.Ids, ct);

            await auditService.LogAsync(user, httpContext,
                "REORDER_HERO_SLIDES", "skpd.hero_slide.reorder", "skpd_hero_slides", heroSettingId,
                "success", "reordered", ct: ct);
            await renderConfigInvalidator.InvalidateHeroSettingAsync(heroSettingId, ct);

            return Results.NoContent();
        });

        return app;
    }

    private static int? ResolveEffectiveSkpdId(ClaimsPrincipal user, int? requestedSkpdId)
    {
        if (user.IsSuperAdmin())
            return requestedSkpdId;

        return user.GetSkpdId();
    }
}
