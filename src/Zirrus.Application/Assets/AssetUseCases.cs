using Zirrus.Application.Audit;
using System.Text.Json;
using Zirrus.Application.Catalogs;
using Zirrus.Application.Storage;
using Zirrus.Domain.Assets;

namespace Zirrus.Application.Assets;

/// <summary>Asset as returned by the API.</summary>
/// <param name="Id">Asset identifier.</param>
/// <param name="CatalogId">Catalog.</param>
/// <param name="FileName">Original file name.</param>
/// <param name="MediaType">Media type.</param>
/// <param name="SizeBytes">Size of the original, once stored.</param>
/// <param name="Sha256">SHA-256 of the original, once stored.</param>
/// <param name="State">Lifecycle state in lowercase, e.g. <c>active</c>.</param>
/// <param name="StatusReason">Reason for rejected or failed assets.</param>
/// <param name="Metadata">User metadata as a JSON object.</param>
/// <param name="Revision">Current revision; the ETag is its quoted form.</param>
/// <param name="CreatedAt">Creation time (UTC).</param>
/// <param name="UpdatedAt">Last change (UTC).</param>
/// <param name="Rating">Rating summary, including the caller's own rating.</param>
/// <param name="ReviewStatus">Review status (ADR 0013): <c>not-required</c>, <c>pending</c>, <c>approved</c>, <c>changes-requested</c> or <c>rejected</c>.</param>
/// <param name="UploadedByYou">The caller uploaded the asset, so the four-eyes rule stops them approving it unless the catalog allows self-approval. The uploader's identity is not exposed.</param>
public sealed record AssetDetails(
    Guid Id,
    Guid CatalogId,
    string FileName,
    string MediaType,
    long? SizeBytes,
    string? Sha256,
    string State,
    string? StatusReason,
    JsonElement Metadata,
    int Revision,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    RatingSummary Rating,
    string ReviewStatus,
    bool UploadedByYou)
{
    /// <summary>Maps an asset to the read model.</summary>
    /// <param name="asset">Asset.</param>
    /// <param name="caller">The caller's subject, or null when unknown.</param>
    /// <param name="myRating">The caller's own stars, or null.</param>
    /// <returns>The details.</returns>
    public static AssetDetails From(Asset asset, string? caller, int? myRating = null)
    {
        ArgumentNullException.ThrowIfNull(asset);
        return new(asset.Id, asset.CatalogId, asset.FileName, asset.MediaType, asset.SizeBytes, asset.Sha256,
            asset.State.ToString().ToLowerInvariant(), asset.StatusReason, ParseObject(asset.Metadata), asset.Revision, asset.CreatedAt, asset.UpdatedAt,
            RatingSummary.From(asset.RatingCount, asset.RatingSum, myRating), ReviewStatusNames.Of(asset.ReviewStatus),
            caller is not null && string.Equals(asset.CreatedBy, caller, StringComparison.Ordinal));
    }

    private static JsonElement ParseObject(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}

/// <summary>An asset in a list (grid view).</summary>
/// <param name="Id">Asset identifier.</param>
/// <param name="FileName">Original file name.</param>
/// <param name="MediaType">Media type.</param>
/// <param name="SizeBytes">Size of the original, once stored.</param>
/// <param name="State">Lifecycle state in lowercase.</param>
/// <param name="StatusReason">Reason for rejected or failed assets.</param>
/// <param name="CreatedAt">Upload time (UTC).</param>
/// <param name="UpdatedAt">Last change (UTC).</param>
/// <param name="Rating">Rating summary; the caller's own rating (mine) is always null in lists.</param>
/// <param name="ReviewStatus">Review status, as in <see cref="AssetDetails"/>.</param>
public sealed record AssetSummary(Guid Id, string FileName, string MediaType, long? SizeBytes, string State, string? StatusReason, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, RatingSummary Rating, string ReviewStatus);

/// <summary>API names of review statuses and decisions.</summary>
public static class ReviewStatusNames
{
    /// <summary>API name of a review status.</summary>
    /// <param name="status">Status.</param>
    /// <returns>Kebab-case name, e.g. <c>not-required</c>.</returns>
    public static string Of(ReviewStatus status) => status switch
    {
        ReviewStatus.NotRequired => "not-required",
        ReviewStatus.Pending => "pending",
        ReviewStatus.Approved => "approved",
        ReviewStatus.ChangesRequested => "changes-requested",
        ReviewStatus.Rejected => "rejected",
        _ => status.ToString().ToLowerInvariant(),
    };

    /// <summary>Parses an API status name.</summary>
    /// <param name="value">Name.</param>
    /// <param name="status">Parsed status.</param>
    /// <returns>Whether the name is known.</returns>
    public static bool TryParse(string? value, out ReviewStatus status)
    {
        foreach (var candidate in Enum.GetValues<ReviewStatus>())
        {
            if (Of(candidate) == value)
            {
                status = candidate;
                return true;
            }
        }

        status = default;
        return false;
    }

    /// <summary>API name of a decision.</summary>
    /// <param name="decision">Decision.</param>
    /// <returns>Kebab-case name, e.g. <c>approve</c>.</returns>
    public static string Of(ReviewDecision decision) => decision switch
    {
        ReviewDecision.ApprovalDisabled => "approval-disabled",
        ReviewDecision.RequestChanges => "request-changes",
        _ => decision.ToString().ToLowerInvariant(),
    };
}

/// <summary>Which assets of a catalog a list or count may include.</summary>
public enum AssetScope
{
    /// <summary>Published assets only: active and approved or not under review (viewers).</summary>
    Published = 0,

    /// <summary>Active assets in any review status (editors' searches).</summary>
    Active = 1,

    /// <summary>Every asset that is not being deleted (editors' unfiltered list).</summary>
    All = 2,
}

/// <summary>Per-user ratings of an asset (ADR 0013).</summary>
/// <param name="Count">Number of ratings.</param>
/// <param name="Average">Average stars rounded to three decimals, or null when unrated.</param>
/// <param name="Mine">The caller's own stars, or null (always null in lists).</param>
public sealed record RatingSummary(int Count, decimal? Average, int? Mine)
{
    /// <summary>Builds the summary from the stored aggregates.</summary>
    /// <param name="count">Number of ratings.</param>
    /// <param name="sum">Sum of their stars.</param>
    /// <param name="mine">The caller's own stars, or null.</param>
    /// <returns>The summary.</returns>
    public static RatingSummary From(int count, int sum, int? mine = null) => new(count, AssetRating.Average(count, sum), mine);
}

/// <summary>Order of an asset list.</summary>
public enum AssetSort
{
    /// <summary>Newest upload first (default).</summary>
    Newest = 0,

    /// <summary>Highest average rating first, unrated last; ties newest first.</summary>
    Rating = 1,
}

/// <summary>A listed asset with the keyset position that continues after it.</summary>
/// <param name="Summary">The asset.</param>
/// <param name="Position">Position for the next page's cursor.</param>
public sealed record AssetListRow(AssetSummary Summary, AssetListPosition Position);

/// <summary>One page of a catalog's assets.</summary>
/// <param name="Items">Assets on this page.</param>
/// <param name="NextCursor">Opaque cursor for the next page, or null at the end.</param>
public sealed record AssetPage(IReadOnlyList<AssetSummary> Items, string? NextCursor);

/// <summary>Counts for a search, scoped exactly like its results (catalog, active assets, filters).</summary>
/// <param name="Total">Number of matching assets.</param>
/// <param name="Categories">Matching assets per category, largest first (at most <see cref="MaxCategories"/>).</param>
public sealed record AssetFacets(int Total, IReadOnlyList<CategoryFacet> Categories)
{
    /// <summary>Maximum number of category facets returned.</summary>
    public const int MaxCategories = 50;
}

/// <summary>Number of matching assets in one category.</summary>
/// <param name="CategoryId">Category.</param>
/// <param name="Name">Category name.</param>
/// <param name="Count">Matching assets assigned to it.</param>
public sealed record CategoryFacet(Guid CategoryId, string Name, int Count);

/// <summary>Keyset position in an asset list.</summary>
/// <param name="CreatedAt">Creation time of the last item seen.</param>
/// <param name="Id">ID of the last item seen (tie-breaker).</param>
/// <param name="RatingAverage">Stored average (0 when unrated) of the last item seen, for <see cref="AssetSort.Rating"/>; null for newest-first.</param>
public readonly record struct AssetListPosition(DateTimeOffset CreatedAt, Guid Id, decimal? RatingAverage = null)
{
    /// <summary>The sort order this position belongs to.</summary>
    public AssetSort Sort => RatingAverage is null ? AssetSort.Newest : AssetSort.Rating;

    /// <summary>Encodes the position as an opaque URL-safe cursor.</summary>
    /// <returns>The cursor.</returns>
    public string Encode()
    {
        var text = $"{CreatedAt.UtcTicks}:{Id:N}";
        if (RatingAverage is { } average)
        {
            text += ":" + average.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture);
        }

        return Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(text)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    /// <summary>Decodes a cursor produced by <see cref="Encode"/>.</summary>
    /// <param name="cursor">Cursor text.</param>
    /// <param name="position">Decoded position.</param>
    /// <returns>Whether the cursor was valid.</returns>
    public static bool TryDecode(string? cursor, out AssetListPosition position)
    {
        position = default;
        if (string.IsNullOrEmpty(cursor) || cursor.Length > 100)
        {
            return false;
        }

        try
        {
            var padded = cursor.Replace('-', '+').Replace('_', '/');
            padded += new string('=', (4 - (padded.Length % 4)) % 4);
            var parts = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(padded)).Split(':');
            if (parts.Length is 2 or 3 && long.TryParse(parts[0], System.Globalization.CultureInfo.InvariantCulture, out var ticks)
                && ticks >= DateTimeOffset.MinValue.UtcTicks && ticks <= DateTimeOffset.MaxValue.UtcTicks
                && Guid.TryParseExact(parts[1], "N", out var id))
            {
                decimal? average = null;
                if (parts.Length == 3)
                {
                    if (!decimal.TryParse(parts[2], System.Globalization.NumberStyles.AllowDecimalPoint, System.Globalization.CultureInfo.InvariantCulture, out var value)
                        || value > AssetRating.MaxStars)
                    {
                        return false;
                    }

                    average = value;
                }

                position = new AssetListPosition(new DateTimeOffset(ticks, TimeSpan.Zero), id, average);
                return true;
            }
        }
        catch (FormatException)
        {
        }

        return false;
    }
}

/// <summary>Port for loading and saving assets; implemented by the infrastructure layer.</summary>
public interface IAssetStore
{
    /// <summary>Loads an asset for change tracking, matching both catalog and ID so a foreign catalog ID never resolves it.</summary>
    /// <param name="catalogId">Catalog.</param>
    /// <param name="assetId">Asset.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    /// <returns>The tracked asset, or null.</returns>
    Task<Asset?> FindAsync(Guid catalogId, Guid assetId, CancellationToken cancellationToken);

    /// <summary>Lists a catalog's assets, excluding deleted ones, newest first or by rating.</summary>
    /// <param name="catalogId">Catalog.</param>
    /// <param name="scope">Which assets the caller may list.</param>
    /// <param name="after">Keyset position to continue after, or null for the first page; its sort matches <paramref name="sort"/>.</param>
    /// <param name="limit">Maximum rows.</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    /// <param name="filter">Optional search criteria.</param>
    /// <param name="sort">Order.</param>
    /// <returns>The rows with their keyset positions.</returns>
    Task<IReadOnlyList<AssetListRow>> ListAsync(Guid catalogId, AssetScope scope, AssetListPosition? after, int limit, CancellationToken cancellationToken, AssetSearchFilter? filter = null, AssetSort sort = AssetSort.Newest);

    /// <summary>Finds a user's own rating of an asset.</summary>
    /// <param name="assetId">Asset.</param>
    /// <param name="subject">User.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    /// <returns>The stars, or null.</returns>
    Task<int?> FindRatingAsync(Guid assetId, string subject, CancellationToken cancellationToken);

    /// <summary>Counts assets matching the filter, in total and per category of the catalog.</summary>
    /// <param name="catalogId">Catalog.</param>
    /// <param name="scope">Which assets the caller may count; the same scope as their list.</param>
    /// <param name="filter">Search criteria (may be empty).</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    /// <returns>The counts.</returns>
    Task<AssetFacets> FacetsAsync(Guid catalogId, AssetScope scope, AssetSearchFilter filter, CancellationToken cancellationToken);

    /// <summary>Loads the latest immutable metadata schema for the asset's organization and catalog.</summary>
    /// <param name="organizationId">Organization.</param>
    /// <param name="catalogId">Catalog.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    /// <returns>The current schema, or null if none is configured.</returns>
    Task<MetadataSchema?> FindMetadataSchemaAsync(Guid organizationId, Guid catalogId, CancellationToken cancellationToken);

    /// <summary>Finds a rendition of an asset.</summary>
    /// <param name="assetId">Asset.</param>
    /// <param name="kind">Rendition kind.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    /// <returns>The rendition, or null.</returns>
    Task<Rendition?> FindRenditionAsync(Guid assetId, string kind, CancellationToken cancellationToken);

    /// <summary>Commits changes to tracked assets, checking the revision each was loaded with.</summary>
    /// <param name="cancellationToken">Cancels the save.</param>
    /// <returns>False when another writer changed the row first (optimistic concurrency).</returns>
    Task<bool> TrySaveChangesAsync(CancellationToken cancellationToken);
}

/// <summary>An open download: content, its type and a file name for <c>Content-Disposition</c>.</summary>
/// <param name="Read">Blob read (possibly a range); the caller disposes it.</param>
/// <param name="MediaType">Content type.</param>
/// <param name="FileName">Download file name.</param>
public sealed record AssetContent(BlobRead Read, string MediaType, string FileName);

/// <summary>
/// Asset reads and metadata edits with catalog permission checks. Viewers see only active assets;
/// a hidden asset is reported as not found so its existence does not leak.
/// </summary>
/// <param name="assets">Asset port.</param>
/// <param name="access">Catalog permission checks.</param>
/// <param name="time">Time source.</param>
/// <param name="blobs">Blob store for downloads.</param>
/// <param name="audit">Audit log; entries are committed with the change they describe.</param>
public sealed class AssetUseCases(IAssetStore assets, CatalogAccess access, TimeProvider time, IBlobStore blobs, IAuditLog audit)
{
    private const string NotFound = "Asset not found.";

    /// <summary>Default page size (ingestion-api-ui.md REST conventions).</summary>
    public const int DefaultPageSize = 50;

    /// <summary>Maximum page size.</summary>
    public const int MaxPageSize = 200;

    /// <summary>Lists the assets of a catalog the caller may see: active ones for viewers, all non-deleted ones for editors.</summary>
    /// <param name="catalogId">Catalog.</param>
    /// <param name="cursor">Cursor from the previous page, or null.</param>
    /// <param name="limit">Page size (1–200; default 50).</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    /// <param name="filter">Optional search criteria.</param>
    /// <param name="sort">Order; a cursor is only valid with the order that produced it.</param>
    /// <returns>The page, or NotFound or Invalid.</returns>
    public async Task<OperationResult<AssetPage>> ListAsync(Guid catalogId, string? cursor, int? limit, CancellationToken cancellationToken, AssetSearchFilter? filter = null, AssetSort sort = AssetSort.Newest)
    {
        if (!await access.CanReadAsync(catalogId, cancellationToken))
        {
            return OperationResult.Fail<AssetPage>(OperationStatus.NotFound, "Catalog not found.");
        }

        if (await ValidateFilterAsync(catalogId, filter, cancellationToken) is { } invalid)
        {
            return OperationResult.Fail<AssetPage>(OperationStatus.Invalid, invalid);
        }

        var size = limit ?? DefaultPageSize;
        if (size is < 1 or > MaxPageSize)
        {
            return OperationResult.Fail<AssetPage>(OperationStatus.Invalid, $"limit must be 1–{MaxPageSize}.");
        }

        AssetListPosition? after = null;
        if (cursor is not null)
        {
            if (!AssetListPosition.TryDecode(cursor, out var position) || position.Sort != sort)
            {
                return OperationResult.Fail<AssetPage>(OperationStatus.Invalid, "Invalid cursor.");
            }

            after = position;
        }

        var canEdit = await access.CanEditAsync(catalogId, cancellationToken);
        var scope = !canEdit ? AssetScope.Published : filter?.HasCriteria == true ? AssetScope.Active : AssetScope.All;
        var rows = await assets.ListAsync(catalogId, scope, after, size + 1, cancellationToken, filter, sort);
        var page = rows.Take(size).ToList();
        var next = rows.Count > size ? page[^1].Position.Encode() : null;
        return OperationResult.Ok(new AssetPage(page.Select(r => r.Summary).ToList(), next));
    }

    /// <summary>
    /// Counts the active assets matching a search, in total and per category. Authorization and scope
    /// are the same as for <see cref="ListAsync"/>, so counts never reveal assets the caller cannot list.
    /// </summary>
    /// <param name="catalogId">Catalog.</param>
    /// <param name="filter">Search criteria (may be empty).</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    /// <returns>The counts, or NotFound or Invalid.</returns>
    public async Task<OperationResult<AssetFacets>> FacetsAsync(Guid catalogId, AssetSearchFilter filter, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        if (!await access.CanReadAsync(catalogId, cancellationToken))
        {
            return OperationResult.Fail<AssetFacets>(OperationStatus.NotFound, "Catalog not found.");
        }

        if (await ValidateFilterAsync(catalogId, filter, cancellationToken) is { } invalid)
        {
            return OperationResult.Fail<AssetFacets>(OperationStatus.Invalid, invalid);
        }

        var scope = await access.CanEditAsync(catalogId, cancellationToken) ? AssetScope.Active : AssetScope.Published;
        return OperationResult.Ok(await assets.FacetsAsync(catalogId, scope, filter, cancellationToken));
    }

    /// <summary>
    /// Checks bounded inputs and, when the catalog has a metadata schema, that every metadata filter
    /// key is a schema field (allowlist; data-storage-search.md, "allowlisted fields").
    /// </summary>
    /// <param name="catalogId">Catalog.</param>
    /// <param name="filter">Criteria, or null.</param>
    /// <param name="cancellationToken">Cancels the schema lookup.</param>
    /// <returns>An error message, or null when the filter is acceptable.</returns>
    private async Task<string?> ValidateFilterAsync(Guid catalogId, AssetSearchFilter? filter, CancellationToken cancellationToken)
    {
        if (filter is null)
        {
            return null;
        }

        if (!filter.IsValid())
        {
            return "Invalid search criteria.";
        }

        if (filter.MetadataJson is null)
        {
            return null;
        }

        var schema = await assets.FindMetadataSchemaAsync(access.OrganizationId, catalogId, cancellationToken);
        if (schema is null)
        {
            return null;
        }

        var unknown = filter.MetadataKeys().FirstOrDefault(key => schema.Fields.All(f => f.Key != key));
        return unknown is null ? null : $"Metadata filter field '{unknown}' is not in the catalog schema.";
    }

    /// <summary>Gets an asset the caller may see.</summary>
    /// <param name="catalogId">Catalog.</param>
    /// <param name="assetId">Asset.</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    /// <returns>The asset or NotFound.</returns>
    public async Task<OperationResult<AssetDetails>> GetAsync(Guid catalogId, Guid assetId, CancellationToken cancellationToken)
    {
        if (!await access.CanReadAsync(catalogId, cancellationToken))
        {
            return OperationResult.Fail<AssetDetails>(OperationStatus.NotFound, NotFound);
        }

        var canEdit = await access.CanEditAsync(catalogId, cancellationToken);
        var asset = await assets.FindAsync(catalogId, assetId, cancellationToken);
        return asset is not null && asset.IsVisibleTo(canEdit)
            ? OperationResult.Ok(AssetDetails.From(asset, access.Subject, await assets.FindRatingAsync(asset.Id, access.Subject!, cancellationToken)))
            : OperationResult.Fail<AssetDetails>(OperationStatus.NotFound, NotFound);
    }

    /// <summary>
    /// Replaces an asset's user metadata. The edit is based on <paramref name="expectedRevision"/>
    /// (If-Match); if the asset changed since, nothing is written and the result is PreconditionFailed.
    /// </summary>
    /// <param name="catalogId">Catalog.</param>
    /// <param name="assetId">Asset.</param>
    /// <param name="metadataJson">New metadata as a JSON object.</param>
    /// <param name="expectedRevision">Revision the client edited.</param>
    /// <param name="cancellationToken">Cancels the update.</param>
    /// <returns>The updated asset, or NotFound, Forbidden, Invalid, Conflict or PreconditionFailed.</returns>
    public async Task<OperationResult<AssetDetails>> UpdateMetadataAsync(
        Guid catalogId, Guid assetId, string metadataJson, int expectedRevision, CancellationToken cancellationToken)
    {
        if (!await access.CanReadAsync(catalogId, cancellationToken))
        {
            return OperationResult.Fail<AssetDetails>(OperationStatus.NotFound, NotFound);
        }

        var canEdit = await access.CanEditAsync(catalogId, cancellationToken);
        var asset = await assets.FindAsync(catalogId, assetId, cancellationToken);
        if (asset is null || !asset.IsVisibleTo(canEdit))
        {
            return OperationResult.Fail<AssetDetails>(OperationStatus.NotFound, NotFound);
        }

        if (!canEdit)
        {
            return OperationResult.Fail<AssetDetails>(OperationStatus.Forbidden, "Editing requires the editor role.");
        }

        if (expectedRevision != asset.Revision)
        {
            return OperationResult.Fail<AssetDetails>(OperationStatus.PreconditionFailed, "The asset revision is stale.");
        }

        AssetMetadata metadata;
        try
        {
            metadata = AssetMetadata.Parse(metadataJson);
            var schema = await assets.FindMetadataSchemaAsync(asset.OrganizationId, catalogId, cancellationToken);
            if (schema is not null)
            {
                MetadataValidation.Validate(metadata, schema);
            }
        }
        catch (ArgumentException e)
        {
            return OperationResult.Fail<AssetDetails>(OperationStatus.Invalid, e.Message);
        }

        try
        {
            asset.UpdateMetadata(metadata, expectedRevision, time.GetUtcNow());
        }
        catch (RevisionMismatchException e)
        {
            return OperationResult.Fail<AssetDetails>(OperationStatus.PreconditionFailed, e.Message);
        }
        catch (InvalidOperationException e)
        {
            return OperationResult.Fail<AssetDetails>(OperationStatus.Conflict, e.Message);
        }

        // The revision check above covers stale clients; the store's concurrency token covers two
        // writers that loaded the same revision at the same time.
        audit.Record(new AuditEntry(AuditActions.MetadataUpdate, access.Subject!, access.OrganizationId, catalogId, asset.Id, $"revision={asset.Revision}"));
        return await assets.TrySaveChangesAsync(cancellationToken)
            ? OperationResult.Ok(AssetDetails.From(asset, access.Subject, await assets.FindRatingAsync(asset.Id, access.Subject!, cancellationToken)))
            : OperationResult.Fail<AssetDetails>(OperationStatus.PreconditionFailed, "The asset was changed by another request.");
    }

    /// <summary>Opens the original of an active asset, optionally a byte range (HTTP Range).</summary>
    /// <param name="catalogId">Catalog.</param>
    /// <param name="assetId">Asset.</param>
    /// <param name="range">Requested range, or null.</param>
    /// <param name="cancellationToken">Cancels the open.</param>
    /// <returns>The content, or NotFound; only active assets are ever served (ADR 0006).</returns>
    /// <exception cref="ArgumentOutOfRangeException">The range is not satisfiable.</exception>
    public async Task<OperationResult<AssetContent>> OpenOriginalAsync(Guid catalogId, Guid assetId, ByteRange? range, CancellationToken cancellationToken)
    {
        var asset = await FindActiveAsync(catalogId, assetId, cancellationToken);
        var read = asset is null ? null : await blobs.OpenAsync(BlobKey.Parse(asset.OriginalKey), range, cancellationToken);
        return read is null
            ? OperationResult.Fail<AssetContent>(OperationStatus.NotFound, NotFound)
            : OperationResult.Ok(new AssetContent(read, asset!.MediaType, asset.FileName));
    }

    /// <summary>Opens a rendition of an active asset.</summary>
    /// <param name="catalogId">Catalog.</param>
    /// <param name="assetId">Asset.</param>
    /// <param name="kind">Rendition kind, e.g. <c>thumbnail</c>.</param>
    /// <param name="cancellationToken">Cancels the open.</param>
    /// <returns>The content, or NotFound.</returns>
    public async Task<OperationResult<AssetContent>> OpenRenditionAsync(Guid catalogId, Guid assetId, string kind, CancellationToken cancellationToken)
    {
        var asset = await FindActiveAsync(catalogId, assetId, cancellationToken);
        var rendition = asset is null ? null : await assets.FindRenditionAsync(asset.Id, kind, cancellationToken);
        var read = rendition is null ? null : await blobs.OpenAsync(BlobKey.Parse(rendition.StorageKey), null, cancellationToken);
        if (read is null)
        {
            return OperationResult.Fail<AssetContent>(OperationStatus.NotFound, "Rendition not found.");
        }

        var extension = rendition!.MediaType == "image/webp" ? "webp" : "jpg";
        return OperationResult.Ok(new AssetContent(read, rendition.MediaType, $"{Path.GetFileNameWithoutExtension(asset!.FileName)}-{kind}.{extension}"));
    }

    private async Task<Asset?> FindActiveAsync(Guid catalogId, Guid assetId, CancellationToken cancellationToken)
    {
        if (!await access.CanReadAsync(catalogId, cancellationToken))
        {
            return null;
        }

        // Editors also open active assets that are held for review, so they can judge them.
        var asset = await assets.FindAsync(catalogId, assetId, cancellationToken);
        return asset is not null && (asset.IsPublished || (asset.State == AssetState.Active && await access.CanEditAsync(catalogId, cancellationToken))) ? asset : null;
    }
}
