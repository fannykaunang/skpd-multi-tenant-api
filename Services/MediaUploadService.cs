using Microsoft.Extensions.Options;
using skpd_multi_tenant_api.Models;
using skpd_multi_tenant_api.Options;

namespace skpd_multi_tenant_api.Services;

public interface IMediaUploadService
{
    Task<MediaUploadResult> UploadAsync(MediaUploadRequest request, CancellationToken ct = default);
}

public sealed class MediaUploadService(
    IWebHostEnvironment environment,
    IOptions<MediaOptions> options,
    ISkpdService skpdService,
    IMediaService mediaService,
    IMediaUrlPolicy mediaUrlPolicy)
    : IMediaUploadService
{
    private readonly MediaOptions _options = options.Value;

    public async Task<MediaUploadResult> UploadAsync(MediaUploadRequest request, CancellationToken ct = default)
    {
        if (request.SkpdId <= 0)
            throw new MediaValidationException("media_not_found", "SKPD tidak ditemukan.");

        var tenant = await skpdService.GetByIdAsync(request.SkpdId, ct);
        if (tenant is null || !tenant.IsActive)
            throw new MediaValidationException("media_not_found", "SKPD tidak ditemukan.");

        var file = request.File;
        if (file.Length <= 0)
            throw new MediaValidationException("invalid_file_type", "File tidak boleh kosong.");

        var signature = await DetectFileAsync(file, ct);
        ValidateUseCase(request.UseCase, signature);
        ValidateSize(signature, file.Length);
        ValidateClaimedMime(file.ContentType, signature.MimeType);

        var now = DateTime.UtcNow;
        var generatedFileName = $"{Guid.NewGuid():N}{signature.Extension}";
        var storagePath = $"/uploads/{request.SkpdId}/{now:yyyy}/{now:MM}/{generatedFileName}";
        mediaUrlPolicy.NormalizeNewStoragePath(storagePath);

        var storageRoot = _options.ResolvePhysicalPath(environment);
        var tenantDirectory = Path.Combine(storageRoot, request.SkpdId.ToString(), now.ToString("yyyy"), now.ToString("MM"));
        var fullTenantDirectory = Path.GetFullPath(tenantDirectory);
        var finalPath = Path.GetFullPath(Path.Combine(fullTenantDirectory, generatedFileName));
        var rootWithSeparator = storageRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!finalPath.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase))
            throw new MediaValidationException("invalid_media_path", "Path media tidak valid.");

        Directory.CreateDirectory(fullTenantDirectory);
        var tempPath = finalPath + $".{Guid.NewGuid():N}.tmp";
        MediaItem? mediaItem = null;
        try
        {
            await using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await file.CopyToAsync(stream, ct);
            }

            if (new FileInfo(tempPath).Length != file.Length)
                throw new MediaValidationException("media_storage_failed", "File gagal disimpan.");

            File.Move(tempPath, finalPath, overwrite: false);

            var originalName = Path.GetFileName(file.FileName);
            if (string.IsNullOrWhiteSpace(originalName))
                originalName = generatedFileName;
            if (originalName.Length > 255)
                originalName = originalName[..255];

            mediaItem = await mediaService.CreateAsync(new MediaItem
            {
                SkpdId = request.SkpdId,
                UploadedBy = request.UserId,
                FileName = originalName,
                Title = string.IsNullOrWhiteSpace(request.Title) ? originalName : request.Title.Trim(),
                Slug = string.IsNullOrWhiteSpace(request.Slug) ? GenerateSlug(request.Title ?? originalName) : GenerateSlug(request.Slug),
                Description = string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim(),
                FilePath = storagePath,
                FileType = signature.MimeType,
                FileSize = checked((int)file.Length),
            }, ct);

            return new MediaUploadResult
            {
                Media = mediaItem,
                StoragePath = storagePath,
                PublicUrl = mediaUrlPolicy.ResolvePublicMediaUrl(storagePath) ?? storagePath,
                OriginalName = originalName,
                MimeType = signature.MimeType,
                SizeBytes = file.Length
            };
        }
        catch
        {
            TryDelete(tempPath);
            if (mediaItem is null)
                TryDelete(finalPath);
            throw;
        }
    }

    private void ValidateSize(DetectedFile signature, long size)
    {
        var limit = signature.Kind == MediaFileKind.Pdf ? _options.MaxPdfBytes : _options.MaxImageBytes;
        if (size > limit)
            throw new MediaValidationException("file_too_large", "Ukuran file melebihi batas.");
    }

    private static void ValidateUseCase(MediaUseCase useCase, DetectedFile signature)
    {
        var allowed = useCase switch
        {
            MediaUseCase.Document => signature.Kind == MediaFileKind.Pdf,
            MediaUseCase.GalleryImage or MediaUseCase.MediaLibrary =>
                signature.Kind is MediaFileKind.Jpeg or MediaFileKind.Png or MediaFileKind.Webp or MediaFileKind.Gif or MediaFileKind.Pdf,
            _ => signature.Kind is MediaFileKind.Jpeg or MediaFileKind.Png or MediaFileKind.Webp,
        };

        if (!allowed)
            throw new MediaValidationException("invalid_file_type", "File tidak didukung.");
    }

    private static void ValidateClaimedMime(string? claimedMime, string detectedMime)
    {
        if (string.IsNullOrWhiteSpace(claimedMime))
            throw new MediaValidationException("invalid_file_type", "File tidak didukung.");
        if (!string.Equals(claimedMime.Trim(), detectedMime, StringComparison.OrdinalIgnoreCase))
            throw new MediaValidationException("file_signature_mismatch", "Isi file tidak sesuai tipe yang diklaim.");
    }

    private static async Task<DetectedFile> DetectFileAsync(IFormFile file, CancellationToken ct)
    {
        var extension = Path.GetExtension(file.FileName).ToLowerInvariant();
        var buffer = new byte[16];
        int read;
        await using (var stream = file.OpenReadStream())
            read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct);

        var detected = read switch
        {
            >= 3 when buffer[0] == 0xFF && buffer[1] == 0xD8 && buffer[2] == 0xFF =>
                new DetectedFile(MediaFileKind.Jpeg, ".jpg", "image/jpeg"),
            >= 8 when buffer[0] == 0x89 && buffer[1] == 0x50 && buffer[2] == 0x4E && buffer[3] == 0x47
                      && buffer[4] == 0x0D && buffer[5] == 0x0A && buffer[6] == 0x1A && buffer[7] == 0x0A =>
                new DetectedFile(MediaFileKind.Png, ".png", "image/png"),
            >= 6 when buffer[0] == 0x47 && buffer[1] == 0x49 && buffer[2] == 0x46 && buffer[3] == 0x38
                      && (buffer[4] == 0x37 || buffer[4] == 0x39) && buffer[5] == 0x61 =>
                new DetectedFile(MediaFileKind.Gif, ".gif", "image/gif"),
            >= 12 when buffer[0] == 0x52 && buffer[1] == 0x49 && buffer[2] == 0x46 && buffer[3] == 0x46
                       && buffer[8] == 0x57 && buffer[9] == 0x45 && buffer[10] == 0x42 && buffer[11] == 0x50 =>
                new DetectedFile(MediaFileKind.Webp, ".webp", "image/webp"),
            >= 4 when buffer[0] == 0x25 && buffer[1] == 0x50 && buffer[2] == 0x44 && buffer[3] == 0x46 =>
                new DetectedFile(MediaFileKind.Pdf, ".pdf", "application/pdf"),
            _ => throw new MediaValidationException("invalid_file_type", "File tidak didukung.")
        };

        if (extension is ".svg" or ".html" or ".htm" or ".js" or ".exe" or ".sh" or ".xml"
            || !IsExtensionCompatible(extension, detected))
        {
            throw new MediaValidationException("file_signature_mismatch", "Isi file tidak sesuai tipe yang diklaim.");
        }

        return detected;
    }

    private static bool IsExtensionCompatible(string extension, DetectedFile detected) =>
        detected.Kind switch
        {
            MediaFileKind.Jpeg => extension is ".jpg" or ".jpeg",
            _ => extension == detected.Extension,
        };

    private static string GenerateSlug(string? text)
    {
        var source = string.IsNullOrWhiteSpace(text) ? "media" : text.Trim().ToLowerInvariant();
        var chars = source.Select(static c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray();
        var slug = new string(chars).Trim('-');
        while (slug.Contains("--", StringComparison.Ordinal))
            slug = slug.Replace("--", "-", StringComparison.Ordinal);
        return string.IsNullOrWhiteSpace(slug) ? "media" : slug;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Cleanup failure must not hide the original upload error.
        }
    }

    private sealed record DetectedFile(MediaFileKind Kind, string Extension, string MimeType);

    private enum MediaFileKind
    {
        Jpeg,
        Png,
        Webp,
        Gif,
        Pdf
    }
}
