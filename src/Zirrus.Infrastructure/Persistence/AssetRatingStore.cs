using Microsoft.EntityFrameworkCore;
using Zirrus.Application.Assets;

namespace Zirrus.Infrastructure.Persistence;

/// <summary>
/// Writes per-user ratings and the asset's aggregates in one transaction (ADR 0013). The asset row is
/// locked first, so concurrent ratings of the same asset are serialized and each recomputation sees
/// every committed rating; the aggregates therefore cannot drift from <c>asset_ratings</c>.
/// </summary>
/// <param name="db">Database context; its pending audit entry is saved with the change.</param>
internal sealed class AssetRatingStore(ZirrusDbContext db) : IAssetRatingStore
{
    /// <inheritdoc />
    public async Task<RatingWrite?> WriteAsync(Guid catalogId, Guid assetId, string subject, int? stars, bool includeUnpublished, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        // Only active assets the caller may see can be rated (viewers: published only, ADR 0013); FOR UPDATE
        // holds off deletion, review decisions and other raters until commit.
        var locked = await db.Database.SqlQuery<Guid>($"""
            SELECT id AS "Value" FROM assets
            WHERE catalog_id = {catalogId} AND id = {assetId} AND state = 'Active'
              AND ({includeUnpublished} OR review_status IN ('NotRequired', 'Approved'))
            FOR UPDATE
            """).ToListAsync(cancellationToken);
        if (locked.Count == 0)
        {
            return null;
        }

        var previous = await db.Database.SqlQuery<short>($"""
            SELECT stars AS "Value" FROM asset_ratings WHERE asset_id = {assetId} AND subject = {subject}
            """).ToListAsync(cancellationToken);
        int? current = previous.Count == 0 ? null : previous[0];
        if (current == stars)
        {
            // Nothing to change: roll back, and leave the staged audit entry uncommitted.
            var unchanged = await AggregatesAsync(assetId, cancellationToken);
            return new RatingWrite(RatingSummary.From(unchanged.Count, unchanged.Sum, current), Changed: false);
        }

        if (stars is { } value)
        {
            var starValue = (short)value;
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO asset_ratings (catalog_id, asset_id, subject, stars, updated_at)
                VALUES ({catalogId}, {assetId}, {subject}, {starValue}, {now})
                ON CONFLICT (asset_id, subject) DO UPDATE SET stars = EXCLUDED.stars, updated_at = EXCLUDED.updated_at
                """, cancellationToken);
        }
        else
        {
            await db.Database.ExecuteSqlAsync($"""
                DELETE FROM asset_ratings WHERE asset_id = {assetId} AND subject = {subject}
                """, cancellationToken);
        }

        // Ratings do not touch revision or updated_at: they are not edits of the asset.
        await db.Database.ExecuteSqlAsync($"""
            UPDATE assets SET
                rating_count = (SELECT count(*) FROM asset_ratings WHERE asset_id = {assetId}),
                rating_sum = (SELECT coalesce(sum(stars), 0) FROM asset_ratings WHERE asset_id = {assetId})
            WHERE id = {assetId}
            """, cancellationToken);
        var aggregates = await AggregatesAsync(assetId, cancellationToken);

        await db.SaveChangesAsync(cancellationToken); // the staged audit entry
        await transaction.CommitAsync(cancellationToken);
        return new RatingWrite(RatingSummary.From(aggregates.Count, aggregates.Sum, stars), Changed: true);
    }

    private async Task<Aggregates> AggregatesAsync(Guid assetId, CancellationToken cancellationToken) =>
        await db.Database.SqlQuery<Aggregates>($"""
            SELECT rating_count AS "Count", rating_sum AS "Sum" FROM assets WHERE id = {assetId}
            """).SingleAsync(cancellationToken);

    private sealed class Aggregates
    {
        public int Count { get; init; }

        public int Sum { get; init; }
    }
}
