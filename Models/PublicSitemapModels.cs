namespace skpd_multi_tenant_api.Models;

public sealed class PublicSitemapResponse
{
    public PublicSitemapTenantDto Tenant { get; set; } = new();
    public IReadOnlyList<PublicSitemapItemDto> Berita { get; set; } = [];
    public IReadOnlyList<PublicSitemapItemDto> Pages { get; set; } = [];
    public long TotalUrls { get; set; }
}

public sealed class PublicSitemapTenantDto
{
    public string Domain { get; set; } = string.Empty;
    public DateTime? UpdatedAt { get; set; }
}

public sealed class PublicSitemapItemDto
{
    public string Slug { get; set; } = string.Empty;
    public DateTime? LastModified { get; set; }
}
