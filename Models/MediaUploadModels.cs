namespace skpd_multi_tenant_api.Models;

public enum MediaUseCase
{
    SkpdLogo,
    HeroImage,
    HeroSlide,
    BeritaThumbnail,
    GalleryImage,
    TemplatePreview,
    Document,
    MediaLibrary
}

public sealed record MediaUploadRequest(
    int SkpdId,
    long? UserId,
    MediaUseCase UseCase,
    IFormFile File,
    string? Title,
    string? Slug,
    string? Description);

public sealed class MediaUploadResult
{
    public required MediaItem Media { get; init; }
    public required string StoragePath { get; init; }
    public required string PublicUrl { get; init; }
    public required string OriginalName { get; init; }
    public required string MimeType { get; init; }
    public required long SizeBytes { get; init; }
}

public sealed class MediaReference
{
    public required string EntityType { get; init; }
    public required long EntityId { get; init; }
    public required string Field { get; init; }
}

public sealed class MediaValidationException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
