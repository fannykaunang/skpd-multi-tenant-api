using System.Security.Claims;
using skpd_multi_tenant_api.Extensions;
using skpd_multi_tenant_api.Models;
using skpd_multi_tenant_api.Services;

namespace skpd_multi_tenant_api.Endpoints;

public static class UploadEndpoints
{
    public static IEndpointRouteBuilder MapUploadEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/upload")
            .WithTags("Upload")
            .RequireAuthorization()
            .DisableAntiforgery();

        group.MapPost("/image", async (
            IFormFile file,
            ClaimsPrincipal user,
            IMediaUploadService uploadService,
            IAuditService auditService,
            IPublicRenderConfigInvalidator renderConfigInvalidator,
            HttpContext httpContext,
            CancellationToken ct) =>
        {
            httpContext.Response.Headers.Append("Deprecation", "true");
            httpContext.Response.Headers.Append("Link", "</api/v1/media/upload>; rel=\"successor-version\"");

            var skpdId = user.GetSkpdId();
            if (!skpdId.HasValue)
                return Results.Forbid();

            try
            {
                var result = await uploadService.UploadAsync(new MediaUploadRequest(
                    skpdId.Value,
                    user.GetUserId(),
                    MediaUseCase.MediaLibrary,
                    file,
                    Path.GetFileNameWithoutExtension(file.FileName),
                    null,
                    null), ct);

                await auditService.LogAsync(user, httpContext,
                    "UPLOAD_MEDIA_LEGACY", "media.upload_legacy_endpoint", "media", result.Media.Id,
                    "success", "uploaded",
                    oldData: null,
                    newData: new
                    {
                        skpdId = skpdId.Value,
                        mediaId = result.Media.Id,
                        useCase = MediaUseCase.MediaLibrary.ToString(),
                        mimeType = result.MimeType,
                        size = result.SizeBytes
                    },
                    ct);
                await renderConfigInvalidator.InvalidateSkpdAsync(skpdId.Value, ct);

                return Results.Ok(new
                {
                    status = "success",
                    message = "File berhasil diupload",
                    data = new
                    {
                        url = result.StoragePath,
                        mediaId = result.Media.Id,
                        publicUrl = result.PublicUrl,
                        fileName = result.OriginalName,
                        mimeType = result.MimeType,
                        size = result.SizeBytes
                    }
                });
            }
            catch (MediaValidationException ex)
            {
                await auditService.LogAsync(user, httpContext,
                    "UPLOAD_MEDIA_LEGACY", "media.validation_failed", "media", null,
                    "failed", ex.Code,
                    oldData: null,
                    newData: new { skpdId = skpdId.Value, code = ex.Code },
                    ct);
                return Results.BadRequest(new { status = "error", code = ex.Code, message = ex.Message });
            }
        }).RequireAuthorization("CanUploadMedia");

        return app;
    }
}
