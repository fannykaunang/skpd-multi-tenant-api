using MySqlConnector;
using skpd_multi_tenant_api.Models;

namespace skpd_multi_tenant_api.Services;

public interface IBeritaService
{
    Task<IReadOnlyList<Berita>> GetAllAsync(BeritaQueryParams queryParams, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<Berita>> GetPublishedAsync(int skpdId, int? categoryId, int page, int pageSize, CancellationToken cancellationToken = default);
    Task<PublicBeritaPagedResult?> GetPublishedPagedAsync(int skpdId, int page, int pageSize, string? categorySlug, CancellationToken cancellationToken = default);
    Task<Berita?> GetByIdAsync(long id, CancellationToken cancellationToken = default);
    Task<Berita?> GetPublishedByIdAsync(long id, int skpdId, CancellationToken cancellationToken = default);
    Task<Berita?> GetBySlugAsync(string slug, int skpdId, CancellationToken cancellationToken = default);
    Task<Berita?> GetPublishedBySlugAsync(string slug, int skpdId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<Berita>> GetByCategorySlugAsync(int skpdId, string categorySlug, int page = 1, int pageSize = 10, CancellationToken cancellationToken = default);
    Task<Berita> CreateAsync(CreateBeritaRequest request, long userId, CancellationToken cancellationToken = default);
    Task<bool> UpdateAsync(long id, UpdateBeritaRequest request, CancellationToken cancellationToken = default);
    Task<bool> DeleteAsync(long id, CancellationToken cancellationToken = default);
    Task<bool> IncrementViewCountAsync(long id, CancellationToken cancellationToken = default);
    Task<bool> IncrementPublishedViewCountAsync(long id, int skpdId, CancellationToken cancellationToken = default);
}

public sealed class BeritaService(
    IMySqlConnectionFactory connectionFactory,
    IMediaUrlPolicy mediaUrlPolicy) : IBeritaService
{
    internal const int RenderConfigNewsMaxLimit = 24;

    public async Task<IReadOnlyList<Berita>> GetPublishedAsync(
        int skpdId,
        int? categoryId,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        var items = await GetAllAsync(new BeritaQueryParams
        {
            SkpdId = skpdId,
            CategoryId = categoryId,
            Status = "published",
            Page = page,
            PageSize = pageSize
        }, cancellationToken);
        foreach (var item in items)
            NormalizePublicBerita(item);
        return items;
    }

    public async Task<PublicBeritaPagedResult?> GetPublishedPagedAsync(
        int skpdId,
        int page,
        int pageSize,
        string? categorySlug,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.CreateOpenConnectionAsync(cancellationToken);
        var normalizedCategorySlug = NormalizeCategorySlug(categorySlug);
        if (normalizedCategorySlug is not null
            && !await CategoryExistsAsync(connection, skpdId, normalizedCategorySlug, cancellationToken))
        {
            return null;
        }

        var totalItems = await CountPublishedCardsAsync(
            connection,
            skpdId,
            normalizedCategorySlug,
            cancellationToken);
        var totalPages = totalItems == 0
            ? 0
            : (long)Math.Ceiling(totalItems / (double)pageSize);
        var offset = checked((long)(page - 1) * pageSize);
        var items = await GetPublishedCardsAsync(
            connection,
            skpdId,
            pageSize,
            offset,
            normalizedCategorySlug,
            cancellationToken);
        NormalizePublicCards(items);

        return new PublicBeritaPagedResult
        {
            Items = items,
            Page = page,
            PageSize = pageSize,
            TotalItems = totalItems,
            TotalPages = totalPages,
            HasPrevious = page > 1,
            HasNext = page < totalPages
        };
    }

    public async Task<IReadOnlyList<Berita>> GetAllAsync(BeritaQueryParams queryParams, CancellationToken cancellationToken = default)
    {
        var items = new List<Berita>();
        await using var connection = await connectionFactory.CreateOpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();

        var whereConditions = new List<string> { "b.deleted_at IS NULL" };

        if (queryParams.SkpdId.HasValue)
        {
            whereConditions.Add("b.skpd_id = @skpdId");
            command.Parameters.AddWithValue("@skpdId", queryParams.SkpdId.Value);
        }

        if (queryParams.CategoryId.HasValue)
        {
            whereConditions.Add("b.category_id = @categoryId");
            command.Parameters.AddWithValue("@categoryId", queryParams.CategoryId.Value);
        }

        if (!string.IsNullOrWhiteSpace(queryParams.Status))
        {
            whereConditions.Add("b.status = @status");
            command.Parameters.AddWithValue("@status", queryParams.Status);
        }

        var whereClause = string.Join(" AND ", whereConditions);
        var offset = (queryParams.Page - 1) * queryParams.PageSize;

        command.CommandText = $@"SELECT b.id, b.skpd_id, s.nama as skpd_nama, b.category_id, c.name as category_name,
                                       b.title, b.slug, b.excerpt, b.content, b.thumbnail_url, b.galeri,
                                       b.status, b.is_highlight, b.is_commented,
                                       b.published_at, b.view_count, b.created_by, u.username as created_by_name,
                                       b.created_at, b.updated_at
                                FROM berita b
                                LEFT JOIN skpd s ON b.skpd_id = s.id
                                LEFT JOIN users u ON b.created_by = u.id
                                LEFT JOIN categories c ON b.category_id = c.id
                                WHERE {whereClause}
                                ORDER BY b.created_at DESC
                                LIMIT @limit OFFSET @offset";

        command.Parameters.AddWithValue("@limit", queryParams.PageSize);
        command.Parameters.AddWithValue("@offset", offset);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(MapBerita(reader));
        }

        return items;
    }

    public Task<Berita?> GetByIdAsync(long id, CancellationToken cancellationToken = default) =>
        GetByIdInternalAsync(id, null, false, cancellationToken);

    public Task<Berita?> GetPublishedByIdAsync(
        long id,
        int skpdId,
        CancellationToken cancellationToken = default) =>
        NormalizePublicBeritaAsync(GetByIdInternalAsync(id, skpdId, true, cancellationToken));

    private async Task<Berita?> GetByIdInternalAsync(
        long id,
        int? skpdId,
        bool publishedOnly,
        CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.CreateOpenConnectionAsync(cancellationToken);

        Berita? berita;
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = @"SELECT b.id, b.skpd_id, s.nama as skpd_nama, b.category_id, c.name as category_name,
                                           b.title, b.slug, b.excerpt, b.content, b.thumbnail_url, b.galeri,
                                           b.status, b.is_highlight, b.is_commented,
                                           b.published_at, b.view_count, b.created_by, u.username as created_by_name,
                                           b.created_at, b.updated_at
                                    FROM berita b
                                    LEFT JOIN skpd s ON b.skpd_id = s.id
                                    LEFT JOIN users u ON b.created_by = u.id
                                    LEFT JOIN categories c ON b.category_id = c.id
                                    WHERE b.id = @id
                                      AND b.deleted_at IS NULL
                                      AND (@skpdId IS NULL OR b.skpd_id = @skpdId)
                                      AND (@publishedOnly = 0 OR b.status = 'published')
                                    LIMIT 1";
            command.Parameters.AddWithValue("@id", id);
            command.Parameters.AddWithValue("@skpdId", skpdId.HasValue ? (object)skpdId.Value : DBNull.Value);
            command.Parameters.AddWithValue("@publishedOnly", publishedOnly ? 1 : 0);

            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                return null;

            berita = MapBerita(reader);
        }

        // Fetch tags for this berita
        await using var tagCmd = connection.CreateCommand();
        tagCmd.CommandText = @"SELECT t.id, t.name
                               FROM tags t
                               INNER JOIN berita_tags bt ON t.id = bt.tag_id
                               WHERE bt.berita_id = @id
                               ORDER BY t.name";
        tagCmd.Parameters.AddWithValue("@id", id);

        await using var tagReader = await tagCmd.ExecuteReaderAsync(cancellationToken);
        while (await tagReader.ReadAsync(cancellationToken))
        {
            berita.Tags.Add(new Tag
            {
                Id = tagReader.GetInt32("id"),
                Name = tagReader.GetString("name")
            });
        }

        return berita;
    }

    public Task<Berita?> GetBySlugAsync(
        string slug,
        int skpdId,
        CancellationToken cancellationToken = default) =>
        GetBySlugInternalAsync(slug, skpdId, false, cancellationToken);

    public Task<Berita?> GetPublishedBySlugAsync(
        string slug,
        int skpdId,
        CancellationToken cancellationToken = default) =>
        NormalizePublicBeritaAsync(GetBySlugInternalAsync(slug, skpdId, true, cancellationToken));

    private async Task<Berita?> GetBySlugInternalAsync(
        string slug,
        int skpdId,
        bool publishedOnly,
        CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.CreateOpenConnectionAsync(cancellationToken);

        Berita? berita;
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = @"SELECT b.id, b.skpd_id, s.nama as skpd_nama, b.category_id, c.name as category_name,
                                           b.title, b.slug, b.excerpt, b.content, b.thumbnail_url, b.galeri,
                                           b.status, b.is_highlight, b.is_commented,
                                           b.published_at, b.view_count, b.created_by, u.username as created_by_name,
                                           b.created_at, b.updated_at
                                    FROM berita b
                                    LEFT JOIN skpd s ON b.skpd_id = s.id
                                    LEFT JOIN users u ON b.created_by = u.id
                                    LEFT JOIN categories c ON b.category_id = c.id
                                    WHERE b.slug = @slug
                                      AND b.skpd_id = @skpdId
                                      AND b.deleted_at IS NULL
                                      AND (@publishedOnly = 0 OR b.status = 'published')
                                    LIMIT 1";
            command.Parameters.AddWithValue("@slug", slug);
            command.Parameters.AddWithValue("@skpdId", skpdId);
            command.Parameters.AddWithValue("@publishedOnly", publishedOnly ? 1 : 0);

            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                return null;

            berita = MapBerita(reader);
        }

        // Fetch tags
        await using var tagCmd = connection.CreateCommand();
        tagCmd.CommandText = @"SELECT t.id, t.name
                               FROM tags t
                               INNER JOIN berita_tags bt ON t.id = bt.tag_id
                               WHERE bt.berita_id = @id
                               ORDER BY t.name";
        tagCmd.Parameters.AddWithValue("@id", berita.Id);

        await using var tagReader = await tagCmd.ExecuteReaderAsync(cancellationToken);
        while (await tagReader.ReadAsync(cancellationToken))
        {
            berita.Tags.Add(new Tag
            {
                Id = tagReader.GetInt32("id"),
                Name = tagReader.GetString("name")
            });
        }

        return berita;
    }

    public async Task<IReadOnlyList<Berita>> GetByCategorySlugAsync(int skpdId, string categorySlug, int page = 1, int pageSize = 10, CancellationToken cancellationToken = default)
    {
        var items = new List<Berita>();
        await using var connection = await connectionFactory.CreateOpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();

        var offset = (page - 1) * pageSize;

        command.CommandText = @"SELECT b.id, b.skpd_id, s.nama as skpd_nama, b.category_id, c.name as category_name,
                                       b.title, b.slug, b.excerpt, b.content, b.thumbnail_url, b.galeri,
                                       b.status, b.is_highlight, b.is_commented,
                                       b.published_at, b.view_count, b.created_by, u.username as created_by_name,
                                       b.created_at, b.updated_at
                                FROM berita b
                                LEFT JOIN skpd s ON b.skpd_id = s.id
                                LEFT JOIN users u ON b.created_by = u.id
                                INNER JOIN categories c ON b.category_id = c.id
                                WHERE b.skpd_id = @skpdId 
                                  AND c.skpd_id = b.skpd_id
                                  AND c.slug = @categorySlug 
                                  AND b.deleted_at IS NULL
                                  AND b.status = 'published'
                                ORDER BY (b.published_at IS NULL) ASC,
                                         b.published_at DESC,
                                         b.created_at DESC,
                                         b.id DESC
                                LIMIT @limit OFFSET @offset";

        command.Parameters.AddWithValue("@skpdId", skpdId);
        command.Parameters.AddWithValue("@categorySlug", categorySlug);
        command.Parameters.AddWithValue("@limit", pageSize);
        command.Parameters.AddWithValue("@offset", offset);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var item = MapBerita(reader);
            NormalizePublicBerita(item);
            items.Add(item);
        }

        return items;
    }

    public async Task<Berita> CreateAsync(CreateBeritaRequest request, long userId, CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.CreateOpenConnectionAsync(cancellationToken);

        if (request.CategoryId.HasValue)
        {
            await using var checkCommand = connection.CreateCommand();
            checkCommand.CommandText = @"SELECT COUNT(*) FROM categories 
                                        WHERE id = @categoryId AND skpd_id = @skpdId";
            checkCommand.Parameters.AddWithValue("@categoryId", request.CategoryId.Value);
            checkCommand.Parameters.AddWithValue("@skpdId", request.SkpdId);

            var count = Convert.ToInt32(await checkCommand.ExecuteScalarAsync(cancellationToken));
            if (count == 0)
            {
                throw new InvalidOperationException(
                    $"Category ID {request.CategoryId.Value} tidak ditemukan atau bukan milik SKPD ID {request.SkpdId}");
            }
        }

        var thumbnailUrl = NormalizeWritableMediaPath(request.ThumbnailUrl);
        var galeri = NormalizeWritableGalleryJson(request.Galeri);
        await using var command = connection.CreateCommand();

        var publishedAt = request.Status == "published" ? "UTC_TIMESTAMP()" : "NULL";

        command.CommandText = $@"INSERT INTO berita
                                (skpd_id, category_id, title, slug, excerpt, content, thumbnail_url, galeri, status, is_highlight, is_commented, published_at, created_by)
                                VALUES
                                (@skpdId, @categoryId, @title, @slug, @excerpt, @content, @thumbnailUrl, @galeri, @status, @isHighlight, @isCommented, {publishedAt}, @createdBy);
                                SELECT LAST_INSERT_ID();";

        command.Parameters.AddWithValue("@skpdId", request.SkpdId);
        command.Parameters.AddWithValue("@categoryId", request.CategoryId.HasValue ? request.CategoryId.Value : DBNull.Value);
        command.Parameters.AddWithValue("@title", request.Title);
        command.Parameters.AddWithValue("@slug", request.Slug);
        command.Parameters.AddWithValue("@excerpt", request.Excerpt);
        command.Parameters.AddWithValue("@content", request.Content);
        command.Parameters.AddWithValue("@thumbnailUrl", (object?)thumbnailUrl ?? DBNull.Value);
        command.Parameters.AddWithValue("@galeri", (object?)galeri ?? DBNull.Value);
        command.Parameters.AddWithValue("@status", request.Status);
        command.Parameters.AddWithValue("@isHighlight", request.IsHighlight);
        command.Parameters.AddWithValue("@isCommented", request.IsCommented);
        command.Parameters.AddWithValue("@createdBy", userId);

        try
        {
            var id = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken));
            return (await GetByIdAsync(id, cancellationToken))!;
        }
        catch (MySqlException ex) when (ex.Number == 1062)
        {
            throw new InvalidOperationException(
                $"Berita dengan slug '{request.Slug}' sudah ada untuk SKPD ini. Gunakan slug yang berbeda.");
        }
    }

    public async Task<bool> UpdateAsync(long id, UpdateBeritaRequest request, CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.CreateOpenConnectionAsync(cancellationToken);

        var currentBerita = await GetByIdAsync(id, cancellationToken);
        if (currentBerita == null) return false;

        if (request.CategoryId.HasValue)
        {
            await using var checkCommand = connection.CreateCommand();
            checkCommand.CommandText = @"SELECT COUNT(*) FROM categories 
                                        WHERE id = @categoryId AND skpd_id = @skpdId";
            checkCommand.Parameters.AddWithValue("@categoryId", request.CategoryId.Value);
            checkCommand.Parameters.AddWithValue("@skpdId", currentBerita.SkpdId);

            var count = Convert.ToInt32(await checkCommand.ExecuteScalarAsync(cancellationToken));
            if (count == 0)
            {
                throw new InvalidOperationException(
                    $"Category ID {request.CategoryId.Value} tidak ditemukan atau bukan milik SKPD ID {currentBerita.SkpdId}");
            }
        }

        var shouldSetPublishedAt = currentBerita.Status != "published" && request.Status == "published";
        var thumbnailUrl = NormalizeWritableMediaPath(request.ThumbnailUrl);
        var galeri = NormalizeWritableGalleryJson(request.Galeri);

        await using var command = connection.CreateCommand();

        var publishedAtClause = shouldSetPublishedAt ? "published_at = UTC_TIMESTAMP()," : "";

        command.CommandText = $@"UPDATE berita
                                SET category_id = @categoryId,
                                    title = @title,
                                    slug = @slug,
                                    excerpt = @excerpt,
                                    content = @content,
                                    thumbnail_url = @thumbnailUrl,
                                    galeri = @galeri,
                                    status = @status,
                                    is_highlight = @isHighlight,
                                    is_commented = @isCommented,
                                    {publishedAtClause}
                                    updated_at = UTC_TIMESTAMP()
                                WHERE id = @id AND deleted_at IS NULL";

        command.Parameters.AddWithValue("@id", id);
        command.Parameters.AddWithValue("@categoryId", request.CategoryId.HasValue ? request.CategoryId.Value : DBNull.Value);
        command.Parameters.AddWithValue("@title", request.Title);
        command.Parameters.AddWithValue("@slug", request.Slug);
        command.Parameters.AddWithValue("@excerpt", request.Excerpt);
        command.Parameters.AddWithValue("@content", request.Content);
        command.Parameters.AddWithValue("@thumbnailUrl", (object?)thumbnailUrl ?? DBNull.Value);
        command.Parameters.AddWithValue("@galeri", (object?)galeri ?? DBNull.Value);
        command.Parameters.AddWithValue("@status", request.Status);
        command.Parameters.AddWithValue("@isHighlight", request.IsHighlight);
        command.Parameters.AddWithValue("@isCommented", request.IsCommented);

        try
        {
            return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
        }
        catch (MySqlException ex) when (ex.Number == 1062)
        {
            throw new InvalidOperationException(
                $"Berita dengan slug '{request.Slug}' sudah ada untuk SKPD ini. Gunakan slug yang berbeda.");
        }
    }

    public async Task<bool> DeleteAsync(long id, CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.CreateOpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = @"UPDATE berita
                                SET deleted_at = UTC_TIMESTAMP()
                                WHERE id = @id AND deleted_at IS NULL";
        command.Parameters.AddWithValue("@id", id);

        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    public async Task<bool> IncrementViewCountAsync(long id, CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.CreateOpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = @"UPDATE berita
                                SET view_count = view_count + 1
                                WHERE id = @id AND deleted_at IS NULL";
        command.Parameters.AddWithValue("@id", id);

        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    public async Task<bool> IncrementPublishedViewCountAsync(
        long id,
        int skpdId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.CreateOpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = @"
            UPDATE berita
            SET view_count = view_count + 1
            WHERE id = @id
              AND skpd_id = @skpdId
              AND status = 'published'
              AND deleted_at IS NULL";
        command.Parameters.AddWithValue("@id", id);
        command.Parameters.AddWithValue("@skpdId", skpdId);
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    private static Berita MapBerita(MySqlDataReader reader)
    {
        return new Berita
        {
            Id = reader.GetInt64("id"),
            SkpdId = reader.GetInt32("skpd_id"),
            SkpdNama = GetNullableString(reader, "skpd_nama"),
            CategoryId = GetNullableInt(reader, "category_id"),
            CategoryName = GetNullableString(reader, "category_name"),
            Title = reader.GetString("title"),
            Slug = reader.GetString("slug"),
            Excerpt = GetNullableString(reader, "excerpt"),
            Content = GetNullableString(reader, "content"),
            ThumbnailUrl = GetNullableString(reader, "thumbnail_url"),
            Galeri = GetNullableString(reader, "galeri"),
            Status = reader.GetString("status"),
            IsHighlight = !reader.IsDBNull(reader.GetOrdinal("is_highlight")) && reader.GetBoolean("is_highlight"),
            IsCommented = !reader.IsDBNull(reader.GetOrdinal("is_commented")) && reader.GetBoolean("is_commented"),
            PublishedAt = GetNullableDateTime(reader, "published_at"),
            ViewCount = reader.GetInt64("view_count"),
            CreatedBy = GetNullableLong(reader, "created_by"),
            CreatedByName = GetNullableString(reader, "created_by_name"),
            CreatedAt = reader.GetDateTime("created_at"),
            UpdatedAt = GetNullableDateTime(reader, "updated_at")
        };
    }

    internal static async Task<List<PublicBeritaCardDto>> GetPublishedCardsAsync(
        MySqlConnection connection,
        int skpdId,
        int limit,
        long offset,
        string? categorySlug,
        CancellationToken cancellationToken = default)
    {
        limit = Math.Clamp(limit, 1, PublicBeritaPaginationOptions.MaxPageSize);
        var normalizedCategorySlug = NormalizeCategorySlug(categorySlug);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT b.id, b.title, b.slug, b.excerpt, b.thumbnail_url,
                   c.name AS category_name, b.published_at
            {BuildPublicBeritaFromWhere(normalizedCategorySlug is not null)}
            {PublicBeritaOrderBy()}
            LIMIT @limit OFFSET @offset
            """;
        AddPublicBeritaParameters(command, skpdId, normalizedCategorySlug);
        command.Parameters.AddWithValue("@limit", limit);
        command.Parameters.AddWithValue("@offset", offset);

        var items = new List<PublicBeritaCardDto>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(MapPublicBeritaCard(reader));
        }

        return items;
    }

    internal static async Task<List<PublicBeritaCardDto>> GetPublishedCardsForRenderConfigAsync(
        MySqlConnection connection,
        int skpdId,
        int limit,
        CancellationToken cancellationToken = default)
    {
        var take = Math.Clamp(limit, 1, RenderConfigNewsMaxLimit);
        return await GetPublishedCardsAsync(connection, skpdId, take, 0, null, cancellationToken);
    }

    private static async Task<long> CountPublishedCardsAsync(
        MySqlConnection connection,
        int skpdId,
        string? categorySlug,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT COUNT(*)
            {BuildPublicBeritaFromWhere(categorySlug is not null)}
            """;
        AddPublicBeritaParameters(command, skpdId, categorySlug);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken));
    }

    private static async Task<bool> CategoryExistsAsync(
        MySqlConnection connection,
        int skpdId,
        string categorySlug,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*)
            FROM categories
            WHERE skpd_id = @skpdId
              AND slug = @categorySlug
            """;
        command.Parameters.AddWithValue("@skpdId", skpdId);
        command.Parameters.AddWithValue("@categorySlug", categorySlug);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken)) > 0;
    }

    private static string BuildPublicBeritaFromWhere(bool filterByCategory) =>
        filterByCategory
            ? """
              FROM berita b
              INNER JOIN categories c
                ON c.id = b.category_id
               AND c.skpd_id = b.skpd_id
              WHERE b.skpd_id = @skpdId
                AND b.status = @status
                AND b.deleted_at IS NULL
                AND c.slug = @categorySlug
              """
            : """
              FROM berita b
              LEFT JOIN categories c
                ON c.id = b.category_id
               AND c.skpd_id = b.skpd_id
              WHERE b.skpd_id = @skpdId
                AND b.status = @status
                AND b.deleted_at IS NULL
              """;

    private static string PublicBeritaOrderBy() =>
        """
        ORDER BY (b.published_at IS NULL) ASC,
                 b.published_at DESC,
                 b.created_at DESC,
                 b.id DESC
        """;

    private static void AddPublicBeritaParameters(MySqlCommand command, int skpdId, string? categorySlug)
    {
        command.Parameters.AddWithValue("@skpdId", skpdId);
        command.Parameters.AddWithValue("@status", "published");
        if (categorySlug is not null)
            command.Parameters.AddWithValue("@categorySlug", categorySlug);
    }

    private static string? NormalizeCategorySlug(string? categorySlug)
    {
        var normalized = categorySlug?.Trim();
        return string.IsNullOrWhiteSpace(normalized) ? null : normalized;
    }

    private static PublicBeritaCardDto MapPublicBeritaCard(MySqlDataReader reader)
    {
        return new PublicBeritaCardDto
        {
            Id = reader.GetInt64("id"),
            Title = reader.GetString("title"),
            Slug = reader.GetString("slug"),
            Excerpt = GetNullableString(reader, "excerpt"),
            ThumbnailUrl = GetNullableString(reader, "thumbnail_url"),
            CategoryName = GetNullableString(reader, "category_name"),
            PublishedAt = GetNullableDateTime(reader, "published_at")
        };
    }

    private async Task<Berita?> NormalizePublicBeritaAsync(Task<Berita?> task)
    {
        var item = await task;
        if (item is not null)
            NormalizePublicBerita(item);
        return item;
    }

    private void NormalizePublicBerita(Berita item)
    {
        item.ThumbnailUrl = mediaUrlPolicy.ResolvePublicMediaUrl(item.ThumbnailUrl);
        item.Galeri = NormalizeGalleryJson(item.Galeri);
    }

    private void NormalizePublicCards(IEnumerable<PublicBeritaCardDto> items)
    {
        foreach (var item in items)
            item.ThumbnailUrl = mediaUrlPolicy.ResolvePublicMediaUrl(item.ThumbnailUrl);
    }

    private string? NormalizeGalleryJson(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return value;
        try
        {
            var urls = System.Text.Json.JsonSerializer.Deserialize<List<string>>(value);
            if (urls is null)
                return null;
            var normalized = urls
                .Select(mediaUrlPolicy.ResolvePublicMediaUrl)
                .Where(static url => !string.IsNullOrWhiteSpace(url))
                .ToArray();
            return normalized.Length == 0 ? null : System.Text.Json.JsonSerializer.Serialize(normalized);
        }
        catch
        {
            return null;
        }
    }

    private string? NormalizeWritableMediaPath(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        return mediaUrlPolicy.NormalizeNewStoragePath(value);
    }

    private string? NormalizeWritableGalleryJson(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        try
        {
            var urls = System.Text.Json.JsonSerializer.Deserialize<List<string>>(value);
            if (urls is null || urls.Count == 0)
                return null;

            var normalized = urls
                .Select(NormalizeWritableMediaPath)
                .Where(static url => !string.IsNullOrWhiteSpace(url))
                .ToArray();
            return normalized.Length == 0 ? null : System.Text.Json.JsonSerializer.Serialize(normalized);
        }
        catch (System.Text.Json.JsonException)
        {
            throw new MediaValidationException("invalid_media_gallery", "Galeri media tidak valid.");
        }
    }

    private static string? GetNullableString(MySqlDataReader reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
    }

    private static DateTime? GetNullableDateTime(MySqlDataReader reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? null : reader.GetDateTime(ordinal);
    }

    private static long? GetNullableLong(MySqlDataReader reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? null : reader.GetInt64(ordinal);
    }

    private static int? GetNullableInt(MySqlDataReader reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? null : reader.GetInt32(ordinal);
    }
}
