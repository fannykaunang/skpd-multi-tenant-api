using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using skpd_multi_tenant_api.Extensions;
using skpd_multi_tenant_api.Models;
using skpd_multi_tenant_api.Services;

namespace skpd_multi_tenant_api.Endpoints;

public static class SkpdTemplatesEndpoints
{
    public static IEndpointRouteBuilder MapSkpdTemplatesEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/skpd-templates")
            .WithTags("SKPD Templates")
            .RequireAuthorization();

        group.MapGet("/", GetThemeAsync).RequireAuthorization("CanManageSkpdTemplates");
        group.MapGet("/options", GetOptionsAsync).RequireAuthorization("CanManageSkpdTemplates");
        group.MapPut("/theme", UpdateThemeAsync).RequireAuthorization("CanManageSkpdTemplates");
        group.MapPut("/", LegacyUpdateThemeAsync).RequireAuthorization("CanManageSkpdTemplates");

        group.MapPost("/custom-css/validate", ValidateCustomCssAsync);
        group.MapGet("/custom-css", GetCurrentCustomCssAsync);
        group.MapPut("/custom-css", PublishCustomCssAsync);
        group.MapGet("/custom-css/revisions", GetCustomCssRevisionsAsync);
        group.MapPost("/custom-css/rollback/{revisionId:long}", RollbackCustomCssAsync);

        app.MapGet("/api/v1/skpd-templates/public", async (
            string host,
            ITenantResolver tenantResolver,
            ISkpdTemplatesService service,
            CancellationToken ct) =>
        {
            var skpdId = await tenantResolver.ResolveSkpdIdByHostAsync(host, ct);
            if (!skpdId.HasValue) return Results.NotFound();
            var setting = await service.GetBySkpdIdAsync(skpdId.Value, ct);
            return setting is null ? Results.NotFound() : Results.Ok(ToThemeResponse(setting));
        })
        .WithTags("SKPD Templates")
        .RequireRateLimiting("PublicPolicy")
        .AllowAnonymous();

        return app;
    }

    private static async Task<IResult> GetThemeAsync(
        int? skpdId,
        ClaimsPrincipal user,
        ISkpdTemplatesService service,
        CancellationToken ct)
    {
        var effectiveSkpdId = ResolveEffectiveSkpdId(user, skpdId);
        if (!effectiveSkpdId.HasValue) return TenantScopeFailure(user, skpdId);
        var item = await service.GetBySkpdIdAsync(effectiveSkpdId.Value, ct);
        if (item is null)
            return Results.Ok(new { id = 0, skpdId = effectiveSkpdId.Value, templateId = 0 });
        return Results.Ok(ToThemeResponse(item));
    }

    private static async Task<IResult> GetOptionsAsync(ISkpdTemplatesService service, CancellationToken ct) =>
        Results.Ok(new { status = "success", data = await service.GetTemplateOptionsAsync(ct) });

    private static async Task<IResult> UpdateThemeAsync(
        [FromBody] UpdateSkpdThemeRequest request,
        ClaimsPrincipal user,
        HttpContext httpContext,
        ISkpdTemplatesService service,
        IAuditService auditService,
        IPublicRenderConfigInvalidator invalidator,
        CancellationToken ct) =>
        await SaveThemeAsync(request, user, httpContext, service, auditService, invalidator, ct);

    private static async Task<IResult> LegacyUpdateThemeAsync(
        [FromBody] LegacyUpsertSkpdTemplateRequest request,
        ClaimsPrincipal user,
        HttpContext httpContext,
        ISkpdTemplatesService service,
        IAuditService auditService,
        IPublicRenderConfigInvalidator invalidator,
        CancellationToken ct) =>
        await SaveThemeAsync(request, user, httpContext, service, auditService, invalidator, ct);

    private static async Task<IResult> SaveThemeAsync(
        UpdateSkpdThemeRequest request,
        ClaimsPrincipal user,
        HttpContext httpContext,
        ISkpdTemplatesService service,
        IAuditService auditService,
        IPublicRenderConfigInvalidator invalidator,
        CancellationToken ct)
    {
        if (request.ExtraFields?.Keys.Any(key => key.Equals("customCss", StringComparison.OrdinalIgnoreCase)) == true)
            return Results.BadRequest(new { code = "custom_css_separate_endpoint_required", message = "Custom CSS wajib memakai endpoint khusus." });
        if (request.ExtraFields is { Count: > 0 })
            return Results.BadRequest(new { code = "invalid_request", message = "Request memiliki field yang tidak didukung." });
        if (request.TemplateId <= 0)
            return Results.BadRequest(new { code = "invalid_template", message = "templateId wajib diisi." });

        var effectiveSkpdId = ResolveEffectiveSkpdId(user, request.SkpdId);
        if (!effectiveSkpdId.HasValue) return TenantScopeFailure(user, request.SkpdId);
        if (!await service.IsTemplateExistsAsync(request.TemplateId, ct))
            return Results.BadRequest(new { code = "invalid_template", message = "Template tidak ditemukan." });

        var oldData = await service.GetBySkpdIdAsync(effectiveSkpdId.Value, ct);
        var updated = await service.UpsertThemeAsync(effectiveSkpdId.Value, request, ct);
        await auditService.LogAsync(user, httpContext,
            "UPSERT_SKPD_THEME", "skpd.templates.theme_updated", "skpd_templates", updated.Id,
            oldData: oldData is null ? null : ToThemeResponse(oldData), newData: ToThemeResponse(updated), ct: ct);
        await invalidator.InvalidateSkpdAsync(effectiveSkpdId.Value, ct);
        return Results.Ok(new { status = "success", message = "Theme SKPD berhasil disimpan.", data = ToThemeResponse(updated) });
    }

    private static async Task<IResult> ValidateCustomCssAsync(
        [FromBody] CustomCssRequest request,
        ClaimsPrincipal user,
        HttpContext httpContext,
        IAuthorizationService authorization,
        ICustomCssValidationService validator,
        IAuditService auditService,
        CancellationToken ct)
    {
        var access = await AuthorizeCustomCssAsync(request.SkpdId, user, httpContext, authorization, auditService, ct);
        if (access.Error is not null) return access.Error;
        var validation = validator.ValidateAndCompile(request.SourceCss);
        await LogValidationAsync(user, httpContext, auditService, access.SkpdId!.Value, validation, ct);
        return validation.Valid
            ? Results.Ok(ToValidationResponse(validation))
            : Results.BadRequest(new { valid = false, errors = validation.Errors, summary = validation.Summary });
    }

    private static async Task<IResult> GetCurrentCustomCssAsync(
        int? skpdId,
        ClaimsPrincipal user,
        HttpContext httpContext,
        IAuthorizationService authorization,
        ICustomCssService service,
        IAuditService auditService,
        CancellationToken ct)
    {
        var access = await AuthorizeCustomCssAsync(skpdId, user, httpContext, authorization, auditService, ct);
        if (access.Error is not null) return access.Error;
        try
        {
            var current = await service.GetCurrentAsync(access.SkpdId!.Value, ct);
            return current is null ? Results.NotFound() : Results.Ok(current);
        }
        catch (CustomCssMigrationRequiredException) { return MigrationRequired(); }
    }

    private static async Task<IResult> GetCustomCssRevisionsAsync(
        int? skpdId,
        ClaimsPrincipal user,
        HttpContext httpContext,
        IAuthorizationService authorization,
        ICustomCssService service,
        IAuditService auditService,
        CancellationToken ct)
    {
        var access = await AuthorizeCustomCssAsync(skpdId, user, httpContext, authorization, auditService, ct);
        if (access.Error is not null) return access.Error;
        try { return Results.Ok(await service.GetRevisionsAsync(access.SkpdId!.Value, ct)); }
        catch (CustomCssMigrationRequiredException) { return MigrationRequired(); }
    }

    private static async Task<IResult> PublishCustomCssAsync(
        [FromBody] CustomCssRequest request,
        ClaimsPrincipal user,
        HttpContext httpContext,
        IAuthorizationService authorization,
        ICustomCssValidationService validator,
        ICustomCssService service,
        IAuditService auditService,
        IPublicRenderConfigInvalidator invalidator,
        CancellationToken ct)
    {
        var access = await AuthorizeCustomCssAsync(request.SkpdId, user, httpContext, authorization, auditService, ct);
        if (access.Error is not null) return access.Error;
        var validation = validator.ValidateAndCompile(request.SourceCss);
        if (!validation.Valid)
        {
            await LogValidationAsync(user, httpContext, auditService, access.SkpdId!.Value, validation, ct);
            return Results.BadRequest(new { valid = false, errors = validation.Errors, summary = validation.Summary });
        }
        try
        {
            var published = await service.PublishAsync(access.SkpdId!.Value, user.GetUserId(), validation, ct: ct);
            await auditService.LogAsync(user, httpContext,
                published.NoChange ? "CUSTOM_CSS_NO_CHANGE" : "CUSTOM_CSS_PUBLISH",
                published.NoChange ? "custom_css.no_change" : "custom_css.published",
                "skpd_template_css_revisions", published.RevisionId,
                reason: published.NoChange ? "hash_unchanged" : "published", newData: ToAuditMetadata(published), ct: ct);
            if (!published.NoChange) await invalidator.InvalidateSkpdAsync(published.SkpdId, ct);
            return Results.Ok(new { status = published.NoChange ? "no_change" : "published", data = published });
        }
        catch (CustomCssVersionConflictException) { return VersionConflict(); }
        catch (CustomCssMigrationRequiredException) { return MigrationRequired(); }
        catch (InvalidOperationException ex)
        {
            return Results.BadRequest(new { code = "custom_css_template_required", message = ex.Message });
        }
    }

    private static async Task<IResult> RollbackCustomCssAsync(
        long revisionId,
        [FromBody] CustomCssRequest request,
        ClaimsPrincipal user,
        HttpContext httpContext,
        IAuthorizationService authorization,
        ICustomCssValidationService validator,
        ICustomCssService service,
        IAuditService auditService,
        IPublicRenderConfigInvalidator invalidator,
        CancellationToken ct)
    {
        var access = await AuthorizeCustomCssAsync(request.SkpdId, user, httpContext, authorization, auditService, ct);
        if (access.Error is not null) return access.Error;
        try
        {
            var published = await service.RollbackAsync(access.SkpdId!.Value, user.GetUserId(), revisionId, validator, ct);
            if (published is null)
                return Results.NotFound(new { code = "custom_css_revision_not_found", message = "Revision tidak ditemukan." });
            await auditService.LogAsync(user, httpContext,
                "CUSTOM_CSS_ROLLBACK", "custom_css.rollback", "skpd_template_css_revisions", published.RevisionId,
                reason: "rollback_published", newData: ToAuditMetadata(published), ct: ct);
            if (!published.NoChange) await invalidator.InvalidateSkpdAsync(published.SkpdId, ct);
            return Results.Ok(new { status = published.NoChange ? "no_change" : "rolled_back", data = published });
        }
        catch (CustomCssVersionConflictException) { return VersionConflict(); }
        catch (CustomCssMigrationRequiredException) { return MigrationRequired(); }
        catch (InvalidOperationException ex)
        {
            return Results.BadRequest(new { code = "custom_css_invalid", message = ex.Message });
        }
    }

    private static async Task<(int? SkpdId, IResult? Error)> AuthorizeCustomCssAsync(
        int? requestedSkpdId,
        ClaimsPrincipal user,
        HttpContext httpContext,
        IAuthorizationService authorization,
        IAuditService auditService,
        CancellationToken ct)
    {
        var authorized = await authorization.AuthorizeAsync(user, null, "CanManageCustomCss");
        var effectiveSkpdId = ResolveEffectiveSkpdId(user, requestedSkpdId);
        if (!authorized.Succeeded || !effectiveSkpdId.HasValue)
        {
            await auditService.LogAsync(user, httpContext,
                "CUSTOM_CSS_PERMISSION_DENIED", "custom_css.permission_denied", "skpd_templates", null,
                status: "denied", reason: "custom_css_forbidden", newData: new { requestedSkpdId }, ct: ct);
            return (null, Results.Json(new { code = "custom_css_forbidden", message = "Tidak memiliki akses custom CSS." }, statusCode: StatusCodes.Status403Forbidden));
        }
        return (effectiveSkpdId, null);
    }

    private static async Task LogValidationAsync(
        ClaimsPrincipal user,
        HttpContext httpContext,
        IAuditService auditService,
        int skpdId,
        CustomCssValidationResult validation,
        CancellationToken ct) =>
        await auditService.LogAsync(user, httpContext,
            validation.Valid ? "CUSTOM_CSS_VALIDATE" : "CUSTOM_CSS_VALIDATION_FAILED",
            validation.Valid ? "custom_css.validated" : "custom_css.validation_failed",
            "skpd_templates", null,
            status: validation.Valid ? "success" : "rejected",
            reason: validation.Valid ? "valid" : validation.Errors.FirstOrDefault()?.Code ?? "custom_css_invalid",
            newData: new { skpdId, validation.CssHash, validation.Summary, errors = validation.Errors.Select(item => item.Code).Distinct() }, ct: ct);

    private static int? ResolveEffectiveSkpdId(ClaimsPrincipal user, int? requestedSkpdId)
    {
        if (user.IsSuperAdmin()) return requestedSkpdId;
        var claimSkpdId = user.GetSkpdId();
        if (requestedSkpdId.HasValue && requestedSkpdId != claimSkpdId) return null;
        return claimSkpdId;
    }

    private static IResult TenantScopeFailure(ClaimsPrincipal user, int? requestedSkpdId) =>
        user.IsSuperAdmin() && !requestedSkpdId.HasValue
            ? Results.BadRequest(new { code = "skpd_required", message = "SuperAdmin wajib mengirim skpdId." })
            : Results.Forbid();

    private static object ToThemeResponse(SkpdTemplateSetting setting) => new
    {
        setting.Id, setting.SkpdId, setting.TemplateId, setting.PrimaryColor, setting.SecondaryColor,
        setting.FontFamily, setting.HeaderStyle, setting.FooterStyle, setting.HeroLayout,
        setting.CreatedAt, setting.UpdatedAt
    };

    private static object ToValidationResponse(CustomCssValidationResult validation) => new
    {
        valid = true,
        validation.CompiledCss,
        validation.CssHash,
        validation.Summary.SourceBytes,
        validation.Summary.CompiledBytes,
        validation.Summary.RuleCount,
        validation.Summary.SelectorCount,
        validation.Summary.DeclarationCount,
        validation.Summary.MaxNestingDepth,
        validation.Summary.Warnings
    };

    private static object ToAuditMetadata(CustomCssPublishResult result) => new
    {
        result.SkpdId, result.TemplateId, result.RevisionId, result.Version, result.CssHash,
        result.Summary.SourceBytes, result.Summary.CompiledBytes, result.Summary.RuleCount,
        result.Summary.SelectorCount, result.Summary.DeclarationCount, result.RolledBackFromId
    };

    private static IResult MigrationRequired() =>
        Results.Json(new { code = "custom_css_migration_required", message = "Schema custom CSS belum siap." }, statusCode: StatusCodes.Status409Conflict);

    private static IResult VersionConflict() =>
        Results.Json(new { code = "custom_css_version_conflict", message = "Versi CSS berubah. Muat ulang dan coba lagi." }, statusCode: StatusCodes.Status409Conflict);
}
