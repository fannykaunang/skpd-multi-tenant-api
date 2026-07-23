using System.Security.Claims;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using skpd_multi_tenant_api.Extensions;
using skpd_multi_tenant_api.Models;
using skpd_multi_tenant_api.Options;
using skpd_multi_tenant_api.Services;

namespace skpd_multi_tenant_api.Endpoints;

public static class MediaEndpoints
{
    private const int MaxFiles = 8;

    public static IEndpointRouteBuilder MapMediaEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/media")
            .WithTags("Media")
            .RequireAuthorization();

        group.MapGet("/", async (
            ClaimsPrincipal user,
            IMediaService service,
            IMediaUrlPolicy mediaUrlPolicy,
            CancellationToken ct) =>
        {
            var skpdId = user.IsSuperAdmin() ? null : user.GetSkpdId();
            var items = await service.GetAllAsync(skpdId, ct);
            var normalized = items.Select(item => NormalizeMediaItem(item, mediaUrlPolicy));
            return Results.Ok(new { status = "success", data = normalized });
        }).RequireAuthorization("CanViewMedia");

        group.MapPost("/upload", async (
            IFormCollection form,
            ClaimsPrincipal user,
            IMediaUploadService uploadService,
            IAuditService auditService,
            IPublicRenderConfigInvalidator renderConfigInvalidator,
            HttpContext httpContext,
            CancellationToken ct) =>
        {
            var files = form.Files;
            if (files.Count == 0)
                return Results.BadRequest(Error("invalid_file_type", "Tidak ada file yang dipilih."));
            if (files.Count > MaxFiles)
                return Results.BadRequest(Error("invalid_file_type", $"Maksimal {MaxFiles} file per upload."));

            var effectiveSkpdId = ResolveUploadSkpdId(user, form);
            if (!effectiveSkpdId.HasValue)
                return Results.Forbid();

            var useCase = ParseUseCase(form["useCase"].FirstOrDefault(), files);
            if (useCase is null)
                return Results.BadRequest(Error("invalid_file_type", "Use case upload tidak valid."));

            var title = form["title"].FirstOrDefault()?.Trim() ?? string.Empty;
            var description = form["description"].FirstOrDefault()?.Trim();
            var slugInput = form["slug"].FirstOrDefault()?.Trim();
            var slug = !string.IsNullOrEmpty(slugInput) ? GenerateSlug(slugInput)
                : !string.IsNullOrEmpty(title) ? GenerateSlug(title)
                : null;

            var results = new List<object>();
            var errors = new List<object>();
            foreach (var file in files)
            {
                try
                {
                    var upload = await uploadService.UploadAsync(new MediaUploadRequest(
                        effectiveSkpdId.Value,
                        user.GetUserId(),
                        useCase.Value,
                        file,
                        title,
                        slug,
                        description), ct);
                    results.Add(ToUploadResponse(upload));
                }
                catch (MediaValidationException ex)
                {
                    errors.Add(new { file = SafeFileName(file.FileName), code = ex.Code, error = ex.Message });
                    await auditService.LogAsync(user, httpContext,
                        "UPLOAD_MEDIA", "media.validation_failed", "media", null,
                        "failed", ex.Code,
                        oldData: null,
                        newData: new { skpdId = effectiveSkpdId.Value, useCase = useCase.Value.ToString(), code = ex.Code },
                        ct);
                }
            }

            await auditService.LogAsync(user, httpContext,
                "UPLOAD_MEDIA", "media.upload", "media", null,
                errors.Count == 0 ? "success" : "partial", errors.Count == 0 ? "uploaded" : "partial",
                oldData: null,
                newData: new
                {
                    skpdId = effectiveSkpdId.Value,
                    useCase = useCase.Value.ToString(),
                    slug,
                    uploadedCount = results.Count,
                    errorCount = errors.Count
                },
                ct);
            if (results.Count > 0)
                await renderConfigInvalidator.InvalidateSkpdAsync(effectiveSkpdId.Value, ct);

            return Results.Ok(new
            {
                status = errors.Count == 0 ? "success" : "partial",
                message = $"{results.Count} file berhasil diupload" + (errors.Count > 0 ? $", {errors.Count} gagal." : "."),
                data = results,
                errors
            });
        })
        .RequireAuthorization("CanUploadMedia")
        .DisableAntiforgery();

        group.MapDelete("/{id:long}", async (
            long id,
            ClaimsPrincipal user,
            IWebHostEnvironment env,
            IOptions<MediaOptions> mediaOptions,
            IMediaService service,
            IMediaUrlPolicy mediaUrlPolicy,
            IMediaReferenceService referenceService,
            IAuditService auditService,
            IPublicRenderConfigInvalidator renderConfigInvalidator,
            HttpContext httpContext,
            CancellationToken ct) =>
        {
            var existing = user.IsSuperAdmin()
                ? await service.GetByIdAsync(id, ct)
                : user.GetSkpdId() is { } skpdId
                    ? await service.GetByIdForSkpdAsync(id, skpdId, ct)
                    : null;

            if (existing is null)
                return Results.NotFound(Error("media_not_found", "Media tidak ditemukan."));

            var references = await referenceService.FindReferencesAsync(existing, ct);
            if (references.Count > 0)
            {
                await auditService.LogAsync(user, httpContext,
                    "DELETE_MEDIA", "media.delete_blocked_in_use", "media", id,
                    "failed", "media_in_use",
                    oldData: existing,
                    newData: new { references = references.Take(25) },
                    ct);
                return Results.Conflict(new
                {
                    status = "error",
                    code = "media_in_use",
                    message = "Media masih digunakan.",
                    references
                });
            }

            var deleted = await service.DeleteAsync(id, ct);
            if (!deleted)
                return Results.NotFound(Error("media_not_found", "Media tidak ditemukan."));

            TryDeletePhysicalFile(existing, env, mediaOptions.Value, mediaUrlPolicy);

            await auditService.LogAsync(user, httpContext,
                "DELETE_MEDIA", "media.delete", "media", id,
                "success", "deleted",
                oldData: existing, newData: null, ct);
            await renderConfigInvalidator.InvalidateSkpdAsync(existing.SkpdId, ct);

            return Results.Ok(new { status = "success", message = "Media berhasil dihapus." });
        }).RequireAuthorization("CanDeleteMedia");

        return app;
    }

    private static int? ResolveUploadSkpdId(ClaimsPrincipal user, IFormCollection form)
    {
        if (!user.IsSuperAdmin())
            return user.GetSkpdId();

        var skpdIdStr = form["skpdId"].FirstOrDefault();
        return int.TryParse(skpdIdStr, out var skpdId) && skpdId > 0 ? skpdId : user.GetSkpdId();
    }

    private static MediaUseCase? ParseUseCase(string? value, IFormFileCollection files)
    {
        var normalized = value?.Trim().Replace("-", "_").ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(normalized))
            normalized = files.Any(file => string.Equals(file.ContentType, "application/pdf", StringComparison.OrdinalIgnoreCase))
                ? "document"
                : "media_library";

        return normalized switch
        {
            "skpd_logo" => MediaUseCase.SkpdLogo,
            "hero_image" => MediaUseCase.HeroImage,
            "hero_slide" => MediaUseCase.HeroSlide,
            "berita_thumbnail" => MediaUseCase.BeritaThumbnail,
            "gallery_image" => MediaUseCase.GalleryImage,
            "template_preview" => MediaUseCase.TemplatePreview,
            "document" => MediaUseCase.Document,
            "media_library" => MediaUseCase.MediaLibrary,
            _ => null
        };
    }

    private static object ToUploadResponse(MediaUploadResult result) => new
    {
        id = result.Media.Id,
        mediaId = result.Media.Id,
        skpdId = result.Media.SkpdId,
        fileName = result.Media.FileName,
        title = result.Media.Title,
        slug = result.Media.Slug,
        description = result.Media.Description,
        filePath = result.StoragePath,
        storagePath = result.StoragePath,
        publicUrl = result.PublicUrl,
        fileType = result.MimeType,
        mimeType = result.MimeType,
        fileSize = result.SizeBytes,
        sizeBytes = result.SizeBytes,
        createdAt = result.Media.CreatedAt
    };

    private static object NormalizeMediaItem(MediaItem item, IMediaUrlPolicy mediaUrlPolicy) => new
    {
        item.Id,
        item.SkpdId,
        item.SkpdNama,
        item.UploadedBy,
        item.UploadedByName,
        item.FileName,
        item.Title,
        item.Slug,
        item.Description,
        item.FilePath,
        PublicUrl = mediaUrlPolicy.ResolvePublicMediaUrl(item.FilePath),
        item.FileType,
        item.FileSize,
        item.CreatedAt
    };

    private static void TryDeletePhysicalFile(
        MediaItem media,
        IWebHostEnvironment env,
        MediaOptions options,
        IMediaUrlPolicy mediaUrlPolicy)
    {
        try
        {
            var storagePath = mediaUrlPolicy.Classify(media.FilePath).StoragePath;
            if (storagePath is null)
                return;

            var relativeUnderUploads = storagePath["/uploads/".Length..].Replace('/', Path.DirectorySeparatorChar);
            var root = options.ResolvePhysicalPath(env);
            var physicalPath = Path.GetFullPath(Path.Combine(root, relativeUnderUploads));
            var rootWithSeparator = root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!physicalPath.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase))
                return;
            if (File.Exists(physicalPath))
                File.Delete(physicalPath);
        }
        catch
        {
            // Physical cleanup is best effort after the DB record is soft-deleted.
        }
    }

    private static object Error(string code, string message) => new { status = "error", code, message };

    private static string GenerateSlug(string text)
    {
        var slug = text.ToLowerInvariant().Trim();
        slug = Regex.Replace(slug, @"\s+", "-");
        slug = Regex.Replace(slug, @"[^a-z0-9\-]", "");
        slug = slug.Trim('-');
        return slug.Length > 0 ? slug : "media";
    }

    private static string SafeFileName(string fileName)
    {
        var safe = Path.GetFileName(fileName);
        return safe.Length > 255 ? safe[..255] : safe;
    }
}
