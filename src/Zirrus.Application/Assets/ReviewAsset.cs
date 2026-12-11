using Zirrus.Application.Audit;
using Zirrus.Application.Catalogs;
using Zirrus.Domain.Assets;

namespace Zirrus.Application.Assets;

/// <summary>One entry of an asset's review history as returned by the API.</summary>
/// <param name="Decision">Decision, e.g. <c>approve</c>.</param>
/// <param name="From">Review status before.</param>
/// <param name="To">Review status after.</param>
/// <param name="Subject">Reviewer, or <c>system</c>.</param>
/// <param name="Comment">Comment, if any.</param>
/// <param name="CreatedAt">When the decision was made (UTC).</param>
public sealed record ReviewEntry(string Decision, string From, string To, string Subject, string? Comment, DateTimeOffset CreatedAt)
{
    /// <summary>Maps a history entry.</summary>
    /// <param name="review">Entry.</param>
    /// <returns>The read model.</returns>
    public static ReviewEntry Of(AssetReview review)
    {
        ArgumentNullException.ThrowIfNull(review);
        return new(ReviewStatusNames.Of(review.Decision), ReviewStatusNames.Of(review.FromStatus), ReviewStatusNames.Of(review.ToStatus),
            review.Subject, review.Comment, review.CreatedAt);
    }
}

/// <summary>Port for review history and the review queue (ADR 0013).</summary>
public interface IAssetReviewStore
{
    /// <summary>Reads whether the catalog lets uploaders approve their own assets.</summary>
    /// <param name="catalogId">Catalog.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    /// <returns>The setting.</returns>
    Task<bool> AllowsSelfApprovalAsync(Guid catalogId, CancellationToken cancellationToken);

    /// <summary>Stages a history entry; the asset store's next save commits it with the asset change.</summary>
    /// <param name="review">Entry.</param>
    void Add(AssetReview review);

    /// <summary>Lists an asset's review history, newest first.</summary>
    /// <param name="assetId">Asset.</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    /// <returns>The entries.</returns>
    Task<IReadOnlyList<AssetReview>> ListAsync(Guid assetId, CancellationToken cancellationToken);

    /// <summary>Lists a catalog's active assets waiting for review, longest waiting first.</summary>
    /// <param name="catalogId">Catalog.</param>
    /// <param name="after">Keyset position (review change time, ID) to continue after, or null.</param>
    /// <param name="limit">Maximum rows.</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    /// <returns>The rows with their positions.</returns>
    Task<IReadOnlyList<AssetListRow>> QueueAsync(Guid catalogId, AssetListPosition? after, int limit, CancellationToken cancellationToken);
}

/// <summary>
/// Review decisions on assets (ADR 0013). Approvers and organization administrators decide; editors
/// resubmit after changes were requested. Unless the catalog allows self-approval, nobody may approve an
/// asset they uploaded (four-eyes rule). Every decision is revision-checked like a metadata
/// edit, recorded in the history and audited.
/// </summary>
/// <param name="assets">Asset port; its save commits the decision, history entry and audit event together.</param>
/// <param name="reviews">Review history and queue.</param>
/// <param name="access">Catalog permission checks.</param>
/// <param name="time">Time source.</param>
/// <param name="audit">Audit log.</param>
public sealed class ReviewAsset(IAssetStore assets, IAssetReviewStore reviews, CatalogAccess access, TimeProvider time, IAuditLog audit)
{
    private const string NotFound = "Asset not found.";

    /// <summary>Applies a decision.</summary>
    /// <param name="catalogId">Catalog.</param>
    /// <param name="assetId">Asset.</param>
    /// <param name="decision">Decision; <see cref="ReviewDecision.ApprovalDisabled"/> is reserved for the system.</param>
    /// <param name="comment">Comment; required to reject, revoke or request changes.</param>
    /// <param name="expectedRevision">Revision the reviewer saw (If-Match).</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The asset after the decision, or NotFound, Forbidden, Invalid, Conflict or PreconditionFailed.</returns>
    public async Task<OperationResult<AssetDetails>> DecideAsync(Guid catalogId, Guid assetId, ReviewDecision decision, string? comment,
        int expectedRevision, CancellationToken cancellationToken)
    {
        if (access.Subject is not { } subject || !await access.CanReadAsync(catalogId, cancellationToken))
        {
            return OperationResult.Fail<AssetDetails>(OperationStatus.NotFound, NotFound);
        }

        var asset = await assets.FindAsync(catalogId, assetId, cancellationToken);
        if (asset is null || !asset.IsVisibleTo(await access.CanEditAsync(catalogId, cancellationToken)))
        {
            return OperationResult.Fail<AssetDetails>(OperationStatus.NotFound, NotFound);
        }

        if (decision == ReviewDecision.ApprovalDisabled)
        {
            return OperationResult.Fail<AssetDetails>(OperationStatus.Invalid, "Unknown decision.");
        }

        if (AssetReviewRules.IsApproverDecision(decision)
                ? !await access.CanApproveAsync(catalogId, cancellationToken)
                : !await access.CanEditAsync(catalogId, cancellationToken))
        {
            return OperationResult.Fail<AssetDetails>(OperationStatus.Forbidden,
                AssetReviewRules.IsApproverDecision(decision) ? "Review decisions require the approver role." : "Resubmitting requires the editor role.");
        }

        if (decision == ReviewDecision.Approve && string.Equals(asset.CreatedBy, subject, StringComparison.Ordinal)
            && !await reviews.AllowsSelfApprovalAsync(catalogId, cancellationToken))
        {
            return OperationResult.Fail<AssetDetails>(OperationStatus.Forbidden, "You cannot approve an asset you uploaded.");
        }

        AssetReview review;
        try
        {
            review = asset.Decide(decision, subject, comment, expectedRevision, time.GetUtcNow());
        }
        catch (RevisionMismatchException e)
        {
            return OperationResult.Fail<AssetDetails>(OperationStatus.PreconditionFailed, e.Message);
        }
        catch (ReviewTransitionException e)
        {
            return OperationResult.Fail<AssetDetails>(OperationStatus.Conflict, e.Message);
        }
        catch (ArgumentException e)
        {
            return OperationResult.Fail<AssetDetails>(OperationStatus.Invalid, e.Message);
        }

        reviews.Add(review);
        var action = decision switch
        {
            ReviewDecision.Approve => AuditActions.ReviewApprove,
            ReviewDecision.Reject => AuditActions.ReviewReject,
            ReviewDecision.Revoke => AuditActions.ReviewRevoke,
            ReviewDecision.RequestChanges => AuditActions.ReviewRequestChanges,
            ReviewDecision.Resubmit => AuditActions.ReviewResubmit,
            _ => AuditActions.ReviewReopen,
        };
        audit.Record(new AuditEntry(action, subject, access.OrganizationId, catalogId, asset.Id,
            $"from={ReviewStatusNames.Of(review.FromStatus)}; to={ReviewStatusNames.Of(review.ToStatus)}; revision={asset.Revision}"));
        return await assets.TrySaveChangesAsync(cancellationToken)
            ? OperationResult.Ok(AssetDetails.From(asset, subject, await assets.FindRatingAsync(asset.Id, subject, cancellationToken)))
            : OperationResult.Fail<AssetDetails>(OperationStatus.PreconditionFailed, "The asset was changed by another request.");
    }

    /// <summary>Lists an asset's review history, newest first. Editors, approvers and administrators.</summary>
    /// <param name="catalogId">Catalog.</param>
    /// <param name="assetId">Asset.</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    /// <returns>The entries, or NotFound or Forbidden.</returns>
    public async Task<OperationResult<IReadOnlyList<ReviewEntry>>> HistoryAsync(Guid catalogId, Guid assetId, CancellationToken cancellationToken)
    {
        if (!await access.CanReadAsync(catalogId, cancellationToken))
        {
            return OperationResult.Fail<IReadOnlyList<ReviewEntry>>(OperationStatus.NotFound, NotFound);
        }

        var canEdit = await access.CanEditAsync(catalogId, cancellationToken);
        var asset = await assets.FindAsync(catalogId, assetId, cancellationToken);
        if (asset is null || !asset.IsVisibleTo(canEdit))
        {
            return OperationResult.Fail<IReadOnlyList<ReviewEntry>>(OperationStatus.NotFound, NotFound);
        }

        if (!canEdit)
        {
            return OperationResult.Fail<IReadOnlyList<ReviewEntry>>(OperationStatus.Forbidden, "Review history requires the editor role.");
        }

        var entries = await reviews.ListAsync(asset.Id, cancellationToken);
        return OperationResult.Ok<IReadOnlyList<ReviewEntry>>(entries.Select(ReviewEntry.Of).ToList());
    }

    /// <summary>Lists active assets waiting for review, longest waiting first. Editors, approvers and administrators.</summary>
    /// <param name="catalogId">Catalog.</param>
    /// <param name="cursor">Cursor from the previous page, or null.</param>
    /// <param name="limit">Page size (1–200; default 50).</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    /// <returns>The page, or NotFound, Forbidden or Invalid.</returns>
    public async Task<OperationResult<AssetPage>> QueueAsync(Guid catalogId, string? cursor, int? limit, CancellationToken cancellationToken)
    {
        if (!await access.CanReadAsync(catalogId, cancellationToken))
        {
            return OperationResult.Fail<AssetPage>(OperationStatus.NotFound, "Catalog not found.");
        }

        if (!await access.CanEditAsync(catalogId, cancellationToken))
        {
            return OperationResult.Fail<AssetPage>(OperationStatus.Forbidden, "The review queue requires the editor role.");
        }

        var size = limit ?? AssetUseCases.DefaultPageSize;
        if (size is < 1 or > AssetUseCases.MaxPageSize)
        {
            return OperationResult.Fail<AssetPage>(OperationStatus.Invalid, $"limit must be 1–{AssetUseCases.MaxPageSize}.");
        }

        AssetListPosition? after = null;
        if (cursor is not null)
        {
            if (!AssetListPosition.TryDecode(cursor, out var position) || position.Sort != AssetSort.Newest)
            {
                return OperationResult.Fail<AssetPage>(OperationStatus.Invalid, "Invalid cursor.");
            }

            after = position;
        }

        var rows = await reviews.QueueAsync(catalogId, after, size + 1, cancellationToken);
        var page = rows.Take(size).ToList();
        var next = rows.Count > size ? page[^1].Position.Encode() : null;
        return OperationResult.Ok(new AssetPage(page.Select(r => r.Summary).ToList(), next));
    }
}
