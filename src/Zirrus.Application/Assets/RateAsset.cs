using Zirrus.Application.Audit;
using Zirrus.Application.Catalogs;
using Zirrus.Domain.Assets;

namespace Zirrus.Application.Assets;

/// <summary>Result of a rating write.</summary>
/// <param name="Summary">Aggregates after the write, with the caller's own rating.</param>
/// <param name="Changed">False when the stored rating already had the requested value, so nothing was written.</param>
public sealed record RatingWrite(RatingSummary Summary, bool Changed);

/// <summary>Persists per-user ratings and the asset's aggregates together (ADR 0013).</summary>
public interface IAssetRatingStore
{
    /// <summary>
    /// Sets or removes one user's rating of an active asset and recomputes the asset's aggregates in the
    /// same transaction. When something changed, the audit entry staged by the caller is committed with it;
    /// when nothing changed, nothing is committed.
    /// </summary>
    /// <param name="catalogId">Catalog.</param>
    /// <param name="assetId">Asset.</param>
    /// <param name="subject">Rating user.</param>
    /// <param name="stars">New stars, or null to remove the rating.</param>
    /// <param name="includeUnpublished">Also accept active assets held back by review (editors and approvers).</param>
    /// <param name="now">Current time.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>The outcome, or null when the catalog has no such asset the caller may see.</returns>
    Task<RatingWrite?> WriteAsync(Guid catalogId, Guid assetId, string subject, int? stars, bool includeUnpublished, DateTimeOffset now, CancellationToken cancellationToken);
}

/// <summary>
/// Lets anyone who can see an active asset rate it with 1–5 stars, one rating per user (ADR 0013).
/// Viewers can only rate published assets; assets held back by review are not found for them.
/// Ratings do not change the asset's revision, so they never invalidate a metadata edit's ETag.
/// </summary>
/// <param name="store">Rating persistence.</param>
/// <param name="access">Catalog permission checks.</param>
/// <param name="time">Time source.</param>
/// <param name="audit">Audit log; entries are committed with the change they describe.</param>
public sealed class RateAsset(IAssetRatingStore store, CatalogAccess access, TimeProvider time, IAuditLog audit)
{
    private const string NotFound = "Asset not found.";

    /// <summary>Sets the caller's rating.</summary>
    /// <param name="catalogId">Catalog.</param>
    /// <param name="assetId">Asset.</param>
    /// <param name="stars">Stars, 1–5.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>The rating summary, or NotFound or Invalid.</returns>
    public async Task<OperationResult<RatingSummary>> SetAsync(Guid catalogId, Guid assetId, int stars, CancellationToken cancellationToken)
    {
        if (!AssetRating.IsValid(stars))
        {
            return OperationResult.Fail<RatingSummary>(OperationStatus.Invalid, $"stars must be {AssetRating.MinStars}–{AssetRating.MaxStars}.");
        }

        return await WriteAsync(catalogId, assetId, stars, cancellationToken);
    }

    /// <summary>Removes the caller's rating; removing a rating that does not exist succeeds and changes nothing.</summary>
    /// <param name="catalogId">Catalog.</param>
    /// <param name="assetId">Asset.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>The rating summary, or NotFound.</returns>
    public Task<OperationResult<RatingSummary>> ClearAsync(Guid catalogId, Guid assetId, CancellationToken cancellationToken) =>
        WriteAsync(catalogId, assetId, null, cancellationToken);

    private async Task<OperationResult<RatingSummary>> WriteAsync(Guid catalogId, Guid assetId, int? stars, CancellationToken cancellationToken)
    {
        if (access.Subject is not { } subject || !await access.CanReadAsync(catalogId, cancellationToken))
        {
            return OperationResult.Fail<RatingSummary>(OperationStatus.NotFound, NotFound);
        }

        // Staged now, committed by the store only if the rating actually changed.
        audit.Record(stars is { } value
            ? new AuditEntry(AuditActions.RatingSet, subject, access.OrganizationId, catalogId, assetId, $"stars={value}")
            : new AuditEntry(AuditActions.RatingDelete, subject, access.OrganizationId, catalogId, assetId));
        var canEdit = await access.CanEditAsync(catalogId, cancellationToken);
        var result = await store.WriteAsync(catalogId, assetId, subject, stars, canEdit, time.GetUtcNow(), cancellationToken);
        return result is null
            ? OperationResult.Fail<RatingSummary>(OperationStatus.NotFound, NotFound)
            : OperationResult.Ok(result.Summary);
    }
}
