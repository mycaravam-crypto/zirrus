namespace Zirrus.Domain.Assets;

/// <summary>Editorial review status of an asset, independent of its pipeline <see cref="AssetState"/> (ADR 0013).</summary>
public enum ReviewStatus
{
    /// <summary>The catalog did not require approval when the asset was activated; published.</summary>
    NotRequired = 0,

    /// <summary>Waiting for an approver; hidden from viewers.</summary>
    Pending = 1,

    /// <summary>Approved; published.</summary>
    Approved = 2,

    /// <summary>An approver asked the editors for changes; hidden from viewers until resubmitted and approved.</summary>
    ChangesRequested = 3,

    /// <summary>Rejected by an approver; hidden from viewers.</summary>
    Rejected = 4,
}

/// <summary>A reviewer's decision on an asset.</summary>
public enum ReviewDecision
{
    /// <summary>Pending → Approved.</summary>
    Approve = 0,

    /// <summary>Pending → Rejected; needs a comment.</summary>
    Reject = 1,

    /// <summary>Approved or NotRequired → Pending (e.g. a rights issue); needs a comment.</summary>
    Revoke = 2,

    /// <summary>Rejected → Pending.</summary>
    Reopen = 3,

    /// <summary>Pending → Approved because the catalog stopped requiring approval; recorded by the system.</summary>
    ApprovalDisabled = 4,

    /// <summary>Pending → ChangesRequested; needs a comment.</summary>
    RequestChanges = 5,

    /// <summary>ChangesRequested → Pending, by an editor after making the changes.</summary>
    Resubmit = 6,
}

/// <summary>A decision that is not allowed from the asset's current review status.</summary>
public sealed class ReviewTransitionException : InvalidOperationException
{
    /// <summary>Creates the exception.</summary>
    public ReviewTransitionException()
    {
    }

    /// <summary>Creates the exception with a message.</summary>
    /// <param name="message">Message.</param>
    public ReviewTransitionException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message and inner exception.</summary>
    /// <param name="message">Message.</param>
    /// <param name="innerException">Cause.</param>
    public ReviewTransitionException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>One entry of an asset's review history (ADR 0013); append-only.</summary>
public sealed class AssetReview
{
    /// <summary>Maximum length of a review comment.</summary>
    public const int MaxCommentLength = 1000;

    // Materialization constructor for the persistence layer.
    private AssetReview()
    {
        Subject = string.Empty;
    }

    private AssetReview(Asset asset, ReviewDecision decision, ReviewStatus from, string subject, string? comment, DateTimeOffset now)
    {
        Id = Guid.NewGuid();
        OrganizationId = asset.OrganizationId;
        CatalogId = asset.CatalogId;
        AssetId = asset.Id;
        Decision = decision;
        FromStatus = from;
        ToStatus = asset.ReviewStatus;
        Subject = subject;
        Comment = comment;
        CreatedAt = now;
    }

    /// <summary>Entry identifier.</summary>
    public Guid Id { get; private set; }

    /// <summary>Organization.</summary>
    public Guid OrganizationId { get; private set; }

    /// <summary>Catalog.</summary>
    public Guid CatalogId { get; private set; }

    /// <summary>Reviewed asset.</summary>
    public Guid AssetId { get; private set; }

    /// <summary>The decision.</summary>
    public ReviewDecision Decision { get; private set; }

    /// <summary>Review status before the decision.</summary>
    public ReviewStatus FromStatus { get; private set; }

    /// <summary>Review status after the decision.</summary>
    public ReviewStatus ToStatus { get; private set; }

    /// <summary>Subject of the reviewer (or <c>system</c>).</summary>
    public string Subject { get; private set; }

    /// <summary>Reviewer's comment, if any.</summary>
    public string? Comment { get; private set; }

    /// <summary>When the decision was made (UTC).</summary>
    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>Records a decision already applied to <paramref name="asset"/>.</summary>
    /// <param name="asset">Asset, already in its new status.</param>
    /// <param name="decision">Decision.</param>
    /// <param name="from">Status before.</param>
    /// <param name="subject">Reviewer.</param>
    /// <param name="comment">Comment, or null.</param>
    /// <param name="now">Current time.</param>
    /// <returns>The entry.</returns>
    internal static AssetReview Record(Asset asset, ReviewDecision decision, ReviewStatus from, string subject, string? comment, DateTimeOffset now) =>
        new(asset, decision, from, subject, comment, now);
}

/// <summary>Allowed review transitions (ADR 0013).</summary>
public static class AssetReviewRules
{
    /// <summary>Subject recorded for decisions made by the system, not a person.</summary>
    public const string SystemSubject = "system";

    /// <summary>Statuses viewers may see (with <see cref="AssetState.Active"/>).</summary>
    public static readonly IReadOnlySet<ReviewStatus> Published = new HashSet<ReviewStatus> { ReviewStatus.NotRequired, ReviewStatus.Approved };

    /// <summary>Target status of a decision from a status, or null when the decision is not allowed there.</summary>
    /// <param name="decision">Decision.</param>
    /// <param name="from">Current status.</param>
    /// <returns>The new status, or null.</returns>
    public static ReviewStatus? Target(ReviewDecision decision, ReviewStatus from) => (decision, from) switch
    {
        (ReviewDecision.Approve, ReviewStatus.Pending) => ReviewStatus.Approved,
        (ReviewDecision.Reject, ReviewStatus.Pending) => ReviewStatus.Rejected,
        (ReviewDecision.Revoke, ReviewStatus.Approved or ReviewStatus.NotRequired) => ReviewStatus.Pending,
        (ReviewDecision.Reopen, ReviewStatus.Rejected) => ReviewStatus.Pending,
        (ReviewDecision.RequestChanges, ReviewStatus.Pending) => ReviewStatus.ChangesRequested,
        (ReviewDecision.Resubmit, ReviewStatus.ChangesRequested) => ReviewStatus.Pending,
        (ReviewDecision.ApprovalDisabled, ReviewStatus.Pending or ReviewStatus.ChangesRequested) => ReviewStatus.Approved,
        _ => null,
    };

    /// <summary>True when the decision must carry a comment.</summary>
    /// <param name="decision">Decision.</param>
    /// <returns>Whether a comment is required.</returns>
    public static bool RequiresComment(ReviewDecision decision) => decision is ReviewDecision.Reject or ReviewDecision.Revoke or ReviewDecision.RequestChanges;

    /// <summary>True when the decision is an approver's; the others are an editor's (resubmit) or the system's.</summary>
    /// <param name="decision">Decision.</param>
    /// <returns>Whether the approver role is required.</returns>
    public static bool IsApproverDecision(ReviewDecision decision) =>
        decision is ReviewDecision.Approve or ReviewDecision.Reject or ReviewDecision.Revoke or ReviewDecision.Reopen or ReviewDecision.RequestChanges;
}
