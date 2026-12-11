using Microsoft.EntityFrameworkCore;
using Zirrus.Application.Assets;
using Zirrus.Domain.Assets;

namespace Zirrus.Infrastructure.Persistence;

/// <summary>EF Core implementation of <see cref="IAssetReviewStore"/>; shares the request's context with the asset store.</summary>
/// <param name="db">Database context.</param>
internal sealed class AssetReviewStore(ZirrusDbContext db) : IAssetReviewStore
{
    /// <inheritdoc />
    public Task<bool> AllowsSelfApprovalAsync(Guid catalogId, CancellationToken cancellationToken) =>
        db.Catalogs.AsNoTracking().Where(c => c.Id == catalogId).Select(c => c.AllowSelfApproval).SingleOrDefaultAsync(cancellationToken);

    /// <inheritdoc />
    public void Add(AssetReview review) => db.AssetReviews.Add(review);

    /// <inheritdoc />
    public async Task<IReadOnlyList<AssetReview>> ListAsync(Guid assetId, CancellationToken cancellationToken) =>
        await db.AssetReviews.AsNoTracking().Where(r => r.AssetId == assetId)
            .OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id)
            .ToListAsync(cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<AssetListRow>> QueueAsync(Guid catalogId, AssetListPosition? after, int limit, CancellationToken cancellationToken)
    {
        // Oldest first on (review_changed_at, id), matching ix_assets_review_queue.
        var query = db.Assets.AsNoTracking().Where(a => a.CatalogId == catalogId && a.State == AssetState.Active && a.ReviewStatus == ReviewStatus.Pending);
        if (after is { } position)
        {
            query = query.Where(a => a.ReviewChangedAt > position.CreatedAt || (a.ReviewChangedAt == position.CreatedAt && a.Id.CompareTo(position.Id) > 0));
        }

        var rows = await query.OrderBy(a => a.ReviewChangedAt).ThenBy(a => a.Id).Take(limit)
            .Select(a => new { a.Id, a.FileName, a.MediaType, a.SizeBytes, a.State, a.StatusReason, a.CreatedAt, a.UpdatedAt, a.RatingCount, a.RatingSum, a.ReviewStatus, a.ReviewChangedAt })
            .ToListAsync(cancellationToken);
        return rows.Select(a => new AssetListRow(
            new AssetSummary(a.Id, a.FileName, a.MediaType, a.SizeBytes, a.State.ToString().ToLowerInvariant(), a.StatusReason, a.CreatedAt, a.UpdatedAt,
                RatingSummary.From(a.RatingCount, a.RatingSum), ReviewStatusNames.Of(a.ReviewStatus)),
            new AssetListPosition(a.ReviewChangedAt, a.Id))).ToList();
    }
}
