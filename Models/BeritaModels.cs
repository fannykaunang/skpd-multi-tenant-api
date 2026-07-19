namespace skpd_multi_tenant_api.Models;

public sealed class Berita
{
    public long Id { get; set; }
    public int SkpdId { get; set; }
    public string? SkpdNama { get; set; }
    public int? CategoryId { get; set; }
    public string? CategoryName { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Slug { get; set; } = string.Empty;
    public string? Excerpt { get; set; }
    public string? Content { get; set; }
    public string? ThumbnailUrl { get; set; }
    public string? Galeri { get; set; }
    public string Status { get; set; } = "draft";
    public bool IsHighlight { get; set; }
    public bool IsCommented { get; set; }
    public DateTime? PublishedAt { get; set; }
    public long ViewCount { get; set; }
    public long? CreatedBy { get; set; }
    public string? CreatedByName { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public List<Tag> Tags { get; set; } = [];
}

public sealed class CreateBeritaRequest
{
    public int SkpdId { get; set; }
    public int? CategoryId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Slug { get; set; } = string.Empty;
    public string? Excerpt { get; set; }
    public string? Content { get; set; }
    public string? ThumbnailUrl { get; set; }
    public string? Galeri { get; set; }
    public string Status { get; set; } = "draft";
    public bool IsHighlight { get; set; }
    public bool IsCommented { get; set; }
    public List<int>? TagIds { get; set; }
}

public sealed class UpdateBeritaRequest
{
    public int? CategoryId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Slug { get; set; } = string.Empty;
    public string? Excerpt { get; set; }
    public string? Content { get; set; }
    public string? ThumbnailUrl { get; set; }
    public string? Galeri { get; set; }
    public string Status { get; set; } = "draft";
    public bool IsHighlight { get; set; }
    public bool IsCommented { get; set; }
    public List<int>? TagIds { get; set; }
}

public sealed class BeritaQueryParams
{
    public int? SkpdId { get; set; }
    public int? CategoryId { get; set; }
    public string? Status { get; set; }
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 10;
}

public sealed class PublicBeritaCardDto
{
    public long Id { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Slug { get; set; } = string.Empty;
    public string? Excerpt { get; set; }
    public string? ThumbnailUrl { get; set; }
    public string? CategoryName { get; set; }
    public DateTime? PublishedAt { get; set; }
}

public sealed class PublicBeritaPagedResult
{
    public IReadOnlyList<PublicBeritaCardDto> Items { get; set; } = [];
    public int Page { get; set; }
    public int PageSize { get; set; }
    public long TotalItems { get; set; }
    public long TotalPages { get; set; }
    public bool HasPrevious { get; set; }
    public bool HasNext { get; set; }
}

public sealed class PublicBeritaPaginationOptions
{
    public const int DefaultPage = 1;
    public const int DefaultPageSize = 12;
    public const int MaxPageSize = 100;

    public int Page { get; set; } = DefaultPage;
    public int PageSize { get; set; } = DefaultPageSize;
}

public sealed class PublicBeritaPaginationValidationError
{
    public string Code { get; set; } = "invalid_pagination";
    public string Message { get; set; } = "Parameter pagination tidak valid.";
    public Dictionary<string, string[]> Errors { get; set; } = [];
}

public static class PublicBeritaPaginationValidator
{
    public static bool TryValidate(
        string? pageRaw,
        string? pageSizeRaw,
        out PublicBeritaPaginationOptions options,
        out PublicBeritaPaginationValidationError? error)
    {
        options = new PublicBeritaPaginationOptions();
        var errors = new Dictionary<string, List<string>>();

        options.Page = ReadPositiveInt(
            pageRaw,
            PublicBeritaPaginationOptions.DefaultPage,
            int.MaxValue,
            "page",
            errors);
        options.PageSize = ReadPositiveInt(
            pageSizeRaw,
            PublicBeritaPaginationOptions.DefaultPageSize,
            PublicBeritaPaginationOptions.MaxPageSize,
            "pageSize",
            errors);

        if (errors.Count == 0)
        {
            error = null;
            return true;
        }

        error = new PublicBeritaPaginationValidationError
        {
            Errors = errors.ToDictionary(
                item => item.Key,
                item => item.Value.ToArray())
        };
        return false;
    }

    private static int ReadPositiveInt(
        string? raw,
        int defaultValue,
        int maxValue,
        string key,
        Dictionary<string, List<string>> errors)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return defaultValue;

        if (!int.TryParse(raw, out var value))
        {
            AddError(errors, key, "Harus berupa integer.");
            return defaultValue;
        }

        if (value < 1)
        {
            AddError(errors, key, "Harus lebih besar atau sama dengan 1.");
            return defaultValue;
        }

        if (value > maxValue)
        {
            AddError(errors, key, $"Maksimum {maxValue}.");
            return defaultValue;
        }

        return value;
    }

    private static void AddError(Dictionary<string, List<string>> errors, string key, string message)
    {
        if (!errors.TryGetValue(key, out var items))
        {
            items = [];
            errors[key] = items;
        }

        items.Add(message);
    }
}
