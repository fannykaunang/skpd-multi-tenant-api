using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using skpd_multi_tenant_api.Extensions;
using skpd_multi_tenant_api.Models;
using skpd_multi_tenant_api.Services;

namespace skpd_multi_tenant_api.Endpoints;

public static class BeritaEndpoints
{
    public static IEndpointRouteBuilder MapBeritaEndpoints(this IEndpointRouteBuilder app)
    {
        var publicGroup = app.MapGroup("/api/v1/public/berita")
            .WithTags("Public Berita")
            .RequireRateLimiting("PublicPolicy")
            .AllowAnonymous();

        publicGroup.MapGet("/paged", async (
            string? host,
            string? categorySlug,
            HttpContext httpContext,
            ITenantResolver tenantResolver,
            IBeritaService service,
            CancellationToken cancellationToken) =>
        {
            if (!PublicBeritaPaginationValidator.TryValidate(
                    GetQueryValue(httpContext, "page"),
                    GetQueryValue(httpContext, "pageSize"),
                    out var pagination,
                    out var validationError))
            {
                return Results.BadRequest(validationError);
            }

            var skpdId = await tenantResolver.ResolveSkpdIdByHostAsync(host ?? string.Empty, cancellationToken);
            if (!skpdId.HasValue)
                return Results.NotFound(new { status = "error", message = "Tenant tidak ditemukan." });

            var result = await service.GetPublishedPagedAsync(
                skpdId.Value,
                pagination.Page,
                pagination.PageSize,
                categorySlug,
                cancellationToken);
            if (result is null)
            {
                return Results.NotFound(new
                {
                    code = "category_not_found",
                    message = "Kategori tidak ditemukan."
                });
            }

            SetPublicCacheHeaders(httpContext);
            return Results.Ok(result);
        });

        // Deprecated compatibility endpoint. Canonical public list is
        // GET /api/v1/public/berita/paged?host={exact-host}&page=1&pageSize=12.
        publicGroup.MapGet("/", async (
            string host,
            int? categoryId,
            int page,
            int pageSize,
            ITenantResolver tenantResolver,
            IBeritaService service,
            CancellationToken cancellationToken) =>
        {
            var skpdId = await tenantResolver.ResolveSkpdIdByHostAsync(host, cancellationToken);
            if (!skpdId.HasValue)
                return Results.NotFound(new { status = "error", message = "Tenant tidak ditemukan." });

            page = Math.Max(page, 1);
            pageSize = Math.Clamp(pageSize <= 0 ? 10 : pageSize, 1, 50);
            var items = await service.GetPublishedAsync(
                skpdId.Value, categoryId, page, pageSize, cancellationToken);
            return Results.Ok(items);
        })
        .WithMetadata(new ObsoleteAttribute("Use GET /api/v1/public/berita/paged."));

        publicGroup.MapGet("/slug/{slug}", async (
            string slug,
            string host,
            ITenantResolver tenantResolver,
            IBeritaService service,
            CancellationToken cancellationToken) =>
        {
            var skpdId = await tenantResolver.ResolveSkpdIdByHostAsync(host, cancellationToken);
            if (!skpdId.HasValue)
                return Results.NotFound(new { status = "error", message = "Tenant tidak ditemukan." });

            var item = await service.GetPublishedBySlugAsync(slug, skpdId.Value, cancellationToken);
            return item is null ? Results.NotFound() : Results.Ok(item);
        });

        // Deprecated compatibility endpoint. Canonical public category list is
        // GET /api/v1/public/berita/paged?host={exact-host}&categorySlug={slug}.
        publicGroup.MapGet("/category/{categorySlug}", async (
            string categorySlug,
            string host,
            int? page,
            int? pageSize,
            ITenantResolver tenantResolver,
            IBeritaService service,
            CancellationToken cancellationToken) =>
        {
            var skpdId = await tenantResolver.ResolveSkpdIdByHostAsync(host, cancellationToken);
            if (!skpdId.HasValue)
                return Results.NotFound(new { status = "error", message = "Tenant tidak ditemukan." });

            var pageNumber = Math.Max(page ?? 1, 1);
            var take = Math.Clamp(pageSize ?? 10, 1, 50);
            var items = await service.GetByCategorySlugAsync(
                skpdId.Value, categorySlug, pageNumber, take, cancellationToken);
            return Results.Ok(items);
        })
        .WithMetadata(new ObsoleteAttribute("Use GET /api/v1/public/berita/paged with categorySlug."));

        publicGroup.MapPost("/{id:long}/view", async (
            long id,
            string host,
            ITenantResolver tenantResolver,
            IBeritaService service,
            CancellationToken cancellationToken) =>
        {
            var skpdId = await tenantResolver.ResolveSkpdIdByHostAsync(host, cancellationToken);
            if (!skpdId.HasValue)
                return Results.NotFound();

            var success = await service.IncrementPublishedViewCountAsync(id, skpdId.Value, cancellationToken);
            return success ? Results.NoContent() : Results.NotFound();
        });

        var group = app.MapGroup("/api/v1/berita")
            .WithTags("Berita")
            .RequireAuthorization();

        // Protected admin list. Non-SuperAdmin is always scoped to JWT skpd_id.
        group.MapGet("/", async (
            int? skpdId,
            int? categoryId,
            string? status,
            int page,
            int pageSize,
            ClaimsPrincipal user,
            IBeritaService service,
            CancellationToken cancellationToken) =>
        {
            if (!user.IsSuperAdmin())
            {
                skpdId = user.GetSkpdId();
                if (!skpdId.HasValue)
                    return Results.Forbid();
            }

            page = page > 0 ? page : 1;
            pageSize = Math.Clamp(pageSize > 0 ? pageSize : 10, 1, 100);

            var queryParams = new BeritaQueryParams
            {
                SkpdId = skpdId,
                CategoryId = categoryId,
                Status = status,
                Page = page,
                PageSize = pageSize
            };

            var items = await service.GetAllAsync(queryParams, cancellationToken);
            return Results.Ok(items);
        })
        .RequireAuthorization("CanViewBerita");

        group.MapGet("/{id:long}", async (
            long id,
            ClaimsPrincipal user,
            IBeritaService service,
            CancellationToken cancellationToken) =>
        {
            var item = await service.GetByIdAsync(id, cancellationToken);
            if (item is null)
                return Results.NotFound();
            if (!user.CanAccessSkpd(item.SkpdId))
                return Results.Forbid();
            return Results.Ok(item);
        })
        .RequireAuthorization("CanViewBerita");

        group.MapGet("/slug/{slug}", async (
            string slug,
            int skpdId,
            ClaimsPrincipal user,
            IBeritaService service,
            CancellationToken cancellationToken) =>
        {
            var effectiveSkpdId = user.IsSuperAdmin() ? skpdId : user.GetSkpdId();
            if (!effectiveSkpdId.HasValue)
                return Results.Forbid();
            var item = await service.GetBySlugAsync(slug, effectiveSkpdId.Value, cancellationToken);
            return item is null ? Results.NotFound() : Results.Ok(item);
        })
        .RequireAuthorization("CanViewBerita");

        group.MapGet("/category/{skpdId:int}/{categorySlug}", async (
            int skpdId,
            string categorySlug,
            int? page,
            int? pageSize,
            ClaimsPrincipal user,
            IBeritaService service,
            CancellationToken cancellationToken) =>
        {
            var effectiveSkpdId = user.IsSuperAdmin() ? skpdId : user.GetSkpdId();
            if (!effectiveSkpdId.HasValue)
                return Results.Forbid();

            var pageNum = page ?? 1;
            var pageSizeNum = pageSize ?? 10;
            pageNum = pageNum > 0 ? pageNum : 1;
            pageSizeNum = Math.Clamp(pageSizeNum > 0 ? pageSizeNum : 10, 1, 100);

            var items = await service.GetByCategorySlugAsync(
                effectiveSkpdId.Value, categorySlug, pageNum, pageSizeNum, cancellationToken);
            return Results.Ok(items);
        })
        .RequireAuthorization("CanViewBerita");

        // POST create berita - hanya SuperAdmin lintas tenant; Admin/Operator dibatasi ke claim skpd_id.
        group.MapPost("/", async (
            [FromBody] CreateBeritaRequest request,
            ClaimsPrincipal user,
            HttpContext httpContext,
            IBeritaService service,
            ITagService tagService,
            IAuditService auditService,
            INotificationService notificationService,
            IPublicRenderConfigInvalidator renderConfigInvalidator,
            ILoggerFactory loggerFactory,
            CancellationToken cancellationToken) =>
        {
            var logger = loggerFactory.CreateLogger("BeritaEndpoints");
            // Ambil user ID dari JWT claims
            var userIdClaim = user.FindFirst(ClaimTypes.NameIdentifier)?.Value
                           ?? user.FindFirst("sub")?.Value
                           ?? user.FindFirst("userId")?.Value;

            if (string.IsNullOrEmpty(userIdClaim) || !long.TryParse(userIdClaim, out var userId))
            {
                return Results.Unauthorized();
            }

            // Hanya SuperAdmin (manage_all) yang boleh memilih SKPD bebas.
            var canSelectSkpd = user.IsSuperAdmin();

            if (!canSelectSkpd)
            {
                var skpdId = user.GetSkpdId();
                if (!skpdId.HasValue)
                    return Results.Forbid();

                request.SkpdId = skpdId.Value;
            }

            // Operator tanpa permission publish hanya bisa set draft/review
            if (!user.HasPermission("publish_berita") && !user.HasPermission("manage_all"))
            {
                var allowed = new[] { "draft", "review" };
                if (!allowed.Contains(request.Status?.ToLower() ?? "draft"))
                {
                    request.Status = "draft";
                }
            }

            try
            {
                var created = await service.CreateAsync(request, userId, cancellationToken);
                await tagService.SetBeritaTagsAsync(created.Id, request.TagIds ?? [], cancellationToken);

                try
                {
                    var targets = await notificationService.GetUsersToNotifyAsync(
                        created.SkpdId, userId, cancellationToken);
                    logger.LogInformation(
                        "Berita {BeritaId} (skpd={SkpdId}): sending notifications to {Count} user(s).",
                        created.Id, created.SkpdId, targets.Count);
                    var creatorName = user.FindFirst(ClaimTypes.Name)?.Value
                                   ?? user.FindFirst("unique_name")?.Value ?? "Operator";
                    foreach (var targetId in targets)
                        await notificationService.CreateAsync(
                            targetId.ToString(),
                            "Berita Baru Menunggu Tinjauan",
                            $"\"{created.Title}\" telah dibuat oleh {creatorName}.",
                            $"/admin/berita/edit/{created.Id}",
                            "info", cancellationToken);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex,
                        "Notification dispatch failed for berita {BeritaId} — berita creation is unaffected.",
                        created.Id);
                }

                await auditService.LogAsync(user, httpContext,
                    "CREATE_BERITA", "berita.create", "berita", created.Id,
                    "success", "created", oldData: null, newData: created, cancellationToken);
                await renderConfigInvalidator.InvalidateSkpdAsync(created.SkpdId, cancellationToken);
                return Results.Created($"/api/v1/berita/{created.Id}", new
                {
                    status = "success",
                    message = "Berita berhasil dibuat",
                    data = new { id = created.Id }
                });
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { error = "Validation Error", message = ex.Message });
            }
            catch (MediaValidationException ex)
            {
                return Results.BadRequest(new { status = "error", code = ex.Code, message = ex.Message });
            }
        })
        .RequireAuthorization("CanCreateBerita");

        // PUT update berita - SuperAdmin lintas tenant; Admin/Operator hanya objek milik SKPD-nya.
        group.MapPut("/{id:long}", async (
            long id,
            [FromBody] UpdateBeritaRequest request,
            ClaimsPrincipal user,
            HttpContext httpContext,
            IBeritaService service,
            ITagService tagService,
            IAuditService auditService,
            INotificationService notificationService,
            IPublicRenderConfigInvalidator renderConfigInvalidator,
            ILoggerFactory loggerFactory,
            CancellationToken cancellationToken) =>
        {
            var putLogger = loggerFactory.CreateLogger("BeritaEndpoints");

            // Ambil userId untuk notifikasi
            var userIdClaim = user.FindFirst(ClaimTypes.NameIdentifier)?.Value
                           ?? user.FindFirst("sub")?.Value
                           ?? user.FindFirst("userId")?.Value;
            long.TryParse(userIdClaim, out var currentUserId);

            // Fetch existing untuk audit (sekaligus dipakai untuk SKPD scope check)
            var existing = await service.GetByIdAsync(id, cancellationToken);
            if (existing is null)
                return Results.NotFound(new { status = "error", message = "Berita tidak ditemukan" });

            // Gate: hanya yang punya edit_berita (atau manage_all) yang boleh edit
            if (!user.HasPermission("edit_berita"))
                return Results.Forbid();

            if (!user.IsSuperAdmin())
            {
                var skpdId = user.GetSkpdId();
                if (!skpdId.HasValue || existing.SkpdId != skpdId.Value)
                    return Results.Forbid();
            }

            // Operator tanpa permission publish hanya bisa set draft/review
            if (!user.HasPermission("publish_berita") && !user.HasPermission("manage_all"))
            {
                var allowed = new[] { "draft", "review" };
                if (!allowed.Contains(request.Status?.ToLower() ?? "draft"))
                {
                    request.Status = "draft";
                }
            }

            try
            {
                var updated = await service.UpdateAsync(id, request, cancellationToken);

                if (!updated)
                {
                    return Results.NotFound(new { status = "error", message = "Gagal memperbarui berita" });
                }

                if (request.TagIds != null)
                    await tagService.SetBeritaTagsAsync(id, request.TagIds, cancellationToken);

                try
                {
                    var editorName = user.FindFirst(ClaimTypes.Name)?.Value
                                  ?? user.FindFirst("unique_name")?.Value ?? "Editor";
                    var isPublishTransition =
                        string.Equals(request.Status, "published", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(existing.Status, "published", StringComparison.OrdinalIgnoreCase);

                    if (isPublishTransition)
                    {
                        // Notifikasi ke operator pembuat berita
                        if (existing.CreatedBy.HasValue && existing.CreatedBy.Value != currentUserId)
                            await notificationService.CreateAsync(
                                existing.CreatedBy.Value.ToString(),
                                "Berita Anda Telah Diterbitkan",
                                $"\"{existing.Title}\" telah disetujui dan diterbitkan oleh {editorName}.",
                                $"/admin/berita/edit/{id}",
                                "success", cancellationToken);

                        // Notifikasi ke admin SKPD (manage_all + skpd_id = skpdId → bukan SuperAdmin)
                        var admins = await notificationService.GetSkpdAdminsAsync(
                            existing.SkpdId, currentUserId, cancellationToken);
                        putLogger.LogInformation(
                            "Berita {BeritaId} published: notifying creator={CreatorId}, {AdminCount} SKPD admin(s).",
                            id, existing.CreatedBy, admins.Count);
                        foreach (var adminId in admins)
                            await notificationService.CreateAsync(
                                adminId.ToString(),
                                "Berita Diterbitkan",
                                $"\"{existing.Title}\" telah diterbitkan oleh {editorName}.",
                                $"/admin/berita/edit/{id}",
                                "success", cancellationToken);
                    }
                    else
                    {
                        // Update biasa → notifikasi ke editor SKPD (edit_berita, skpd sama, bukan pelaku)
                        var editors = await notificationService.GetEditorsBySkpdAsync(
                            existing.SkpdId, currentUserId, cancellationToken);
                        putLogger.LogInformation(
                            "Berita {BeritaId} updated: notifying {EditorCount} editor(s).",
                            id, editors.Count);
                        foreach (var editorId in editors)
                            await notificationService.CreateAsync(
                                editorId.ToString(),
                                "Berita Diperbarui",
                                $"\"{existing.Title}\" telah diperbarui oleh {editorName}.",
                                $"/admin/berita/edit/{id}",
                                "info", cancellationToken);
                    }
                }
                catch (Exception ex)
                {
                    putLogger.LogWarning(ex,
                        "Notification dispatch failed for berita update {BeritaId} — update is unaffected.", id);
                }

                await auditService.LogAsync(user, httpContext,
                    "UPDATE_BERITA", "berita.update", "berita", id,
                    "success", "updated", oldData: existing, newData: request, cancellationToken);
                await renderConfigInvalidator.InvalidateSkpdAsync(existing.SkpdId, cancellationToken);
                return Results.Ok(new
                {
                    status = "success",
                    message = "Berita berhasil diperbarui",
                    data = new { id }
                });
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { error = "Validation Error", message = ex.Message });
            }
            catch (MediaValidationException ex)
            {
                return Results.BadRequest(new { status = "error", code = ex.Code, message = ex.Message });
            }
        })
        .RequireAuthorization();

        // DELETE berita - SuperAdmin lintas tenant; Admin/Operator hanya objek milik SKPD-nya.
        group.MapDelete("/{id:long}", async (
            long id,
            ClaimsPrincipal user,
            HttpContext httpContext,
            IBeritaService service,
            IAuditService auditService,
            IPublicRenderConfigInvalidator renderConfigInvalidator,
            CancellationToken cancellationToken) =>
        {
            // Fetch existing untuk audit (sekaligus dipakai untuk SKPD scope check)
            var existing = await service.GetByIdAsync(id, cancellationToken);
            if (existing is null)
                return Results.NotFound(new { status = "error", message = "Berita tidak ditemukan" });

            // Gate: hanya yang punya delete_berita (atau manage_all) yang boleh hapus
            if (!user.HasPermission("delete_berita"))
                return Results.Forbid();

            if (!user.IsSuperAdmin())
            {
                var skpdId = user.GetSkpdId();
                if (!skpdId.HasValue || existing.SkpdId != skpdId.Value)
                    return Results.Forbid();
            }

            var deleted = await service.DeleteAsync(id, cancellationToken);

            if (!deleted)
            {
                return Results.NotFound(new { status = "error", message = "Gagal menghapus berita" });
            }

            await auditService.LogAsync(user, httpContext,
                "DELETE_BERITA", "berita.delete", "berita", id,
                "success", "deleted", oldData: existing, newData: null, cancellationToken);
            await renderConfigInvalidator.InvalidateSkpdAsync(existing.SkpdId, cancellationToken);
            return Results.Ok(new
            {
                status = "success",
                message = "Berita berhasil dihapus",
                data = new { id }
            });
        }).RequireAuthorization();

        return app;
    }

    private static string? GetQueryValue(HttpContext httpContext, string key)
    {
        return httpContext.Request.Query.TryGetValue(key, out var values)
            ? values.FirstOrDefault()
            : null;
    }

    private static void SetPublicCacheHeaders(HttpContext httpContext)
    {
        httpContext.Response.Headers.CacheControl = "public, max-age=60";
    }
}
