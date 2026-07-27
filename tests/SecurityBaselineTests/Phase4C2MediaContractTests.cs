using Microsoft.Extensions.Options;
using skpd_multi_tenant_api.Models;
using skpd_multi_tenant_api.Options;
using skpd_multi_tenant_api.Services;
using Xunit;

namespace SecurityBaselineTests;

public sealed class Phase4C2MediaContractTests
{
    private readonly IMediaUrlPolicy _policy = new MediaUrlPolicy(Options.Create(new MediaOptions
    {
        PublicOrigin = "https://media.merauke.go.id",
        StorageRoot = "wwwroot/uploads"
    }));

    [Fact]
    public void CanonicalTenantStoragePath_IsWritableAndPubliclyResolved()
    {
        const string storagePath = "/uploads/12/2026/07/file.webp";

        Assert.Equal(storagePath, _policy.NormalizeNewStoragePath(storagePath));
        Assert.Equal("https://media.merauke.go.id/uploads/12/2026/07/file.webp",
            _policy.ResolvePublicMediaUrl(storagePath));
    }

    [Fact]
    public void LegacyUploadsPath_IsReadCompatibleButNotWritable()
    {
        const string legacyPath = "/uploads/2026/07/legacy.jpg";

        var classified = _policy.Classify(legacyPath);

        Assert.Equal(MediaUrlKind.RelativeLegacy, classified.Kind);
        Assert.Equal("https://media.merauke.go.id/uploads/2026/07/legacy.jpg", classified.PublicUrl);
        Assert.Throws<MediaValidationException>(() => _policy.NormalizeNewStoragePath(legacyPath));
    }

    [Theory]
    [InlineData("https://media.merauke.go.id/uploads/12/2026/07/file.webp")]
    [InlineData("https://media.merauke.go.id/uploads/2026/07/legacy.jpg")]
    public void MediaOriginAbsoluteUrl_ResolvesToConfiguredOrigin(string value)
    {
        Assert.Equal(value, _policy.ResolvePublicMediaUrl(value));
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("data:image/svg+xml,<svg></svg>")]
    [InlineData("file:///var/lib/skpd-media/uploads/1/2026/07/a.jpg")]
    [InlineData("/var/lib/skpd-media/uploads/1/2026/07/a.jpg")]
    [InlineData("https://api.merauke.go.id/uploads/1/2026/07/a.jpg")]
    [InlineData("/tenant-site/dinkes.merauke.go.id/uploads/a.jpg")]
    [InlineData("/uploads/1/2026/../a.jpg")]
    public void UnsafeMediaValues_AreRejected(string value)
    {
        Assert.Null(_policy.ResolvePublicMediaUrl(value));
        Assert.Equal(MediaUrlKind.Unsafe, _policy.Classify(value).Kind);
    }
}
