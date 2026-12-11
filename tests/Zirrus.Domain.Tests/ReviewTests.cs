using Zirrus.Domain.Assets;
using Zirrus.Domain.Catalogs;

namespace Zirrus.Domain.Tests;

/// <summary>ADR 0013 phase 2: review status, decisions and roles in the domain.</summary>
public sealed class ReviewTests
{
    private const string Sha = "9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08";
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);
    private readonly Catalog _catalog = Catalog.Create(Guid.NewGuid(), "Press", Now);

    [Theory]
    [InlineData(false, ReviewStatus.NotRequired, true)]
    [InlineData(true, ReviewStatus.Pending, false)]
    public void Activation_holds_assets_for_review_only_when_the_catalog_requires_approval(bool requiresApproval, ReviewStatus expected, bool published)
    {
        var asset = Processing();
        asset.Activate(Now.AddMinutes(1), requiresApproval);
        Assert.Equal((AssetState.Active, expected, published, Now.AddMinutes(1)), (asset.State, asset.ReviewStatus, asset.IsPublished, asset.ReviewChangedAt));
        Assert.True(asset.IsVisibleTo(canEdit: true));
        Assert.Equal(published, asset.IsVisibleTo(canEdit: false));
    }

    [Theory]
    [InlineData(ReviewStatus.Pending, ReviewDecision.Approve, ReviewStatus.Approved)]
    [InlineData(ReviewStatus.Pending, ReviewDecision.Reject, ReviewStatus.Rejected)]
    [InlineData(ReviewStatus.Approved, ReviewDecision.Revoke, ReviewStatus.Pending)]
    [InlineData(ReviewStatus.NotRequired, ReviewDecision.Revoke, ReviewStatus.Pending)]
    [InlineData(ReviewStatus.Rejected, ReviewDecision.Reopen, ReviewStatus.Pending)]
    [InlineData(ReviewStatus.Pending, ReviewDecision.RequestChanges, ReviewStatus.ChangesRequested)]
    [InlineData(ReviewStatus.ChangesRequested, ReviewDecision.Resubmit, ReviewStatus.Pending)]
    public void Allowed_decisions_change_the_status_bump_the_revision_and_record_history(ReviewStatus from, ReviewDecision decision, ReviewStatus to)
    {
        var asset = InStatus(from);
        var revision = asset.Revision;
        var review = asset.Decide(decision, "rita", "reason", revision, Now.AddHours(1));
        Assert.Equal((to, revision + 1, Now.AddHours(1)), (asset.ReviewStatus, asset.Revision, asset.ReviewChangedAt));
        Assert.Equal((asset.Id, asset.CatalogId, decision, from, to, "rita", "reason"),
            (review.AssetId, review.CatalogId, review.Decision, review.FromStatus, review.ToStatus, review.Subject, review.Comment));
    }

    [Theory]
    [InlineData(ReviewStatus.NotRequired, ReviewDecision.Approve)]
    [InlineData(ReviewStatus.Approved, ReviewDecision.Approve)]
    [InlineData(ReviewStatus.Rejected, ReviewDecision.Approve)]
    [InlineData(ReviewStatus.Approved, ReviewDecision.Reject)]
    [InlineData(ReviewStatus.Pending, ReviewDecision.Revoke)]
    [InlineData(ReviewStatus.Pending, ReviewDecision.Reopen)]
    [InlineData(ReviewStatus.Approved, ReviewDecision.Reopen)]
    [InlineData(ReviewStatus.Approved, ReviewDecision.RequestChanges)]
    [InlineData(ReviewStatus.ChangesRequested, ReviewDecision.RequestChanges)]
    [InlineData(ReviewStatus.ChangesRequested, ReviewDecision.Approve)]
    [InlineData(ReviewStatus.Pending, ReviewDecision.Resubmit)]
    [InlineData(ReviewStatus.Rejected, ReviewDecision.Resubmit)]
    public void Other_decisions_are_refused_and_change_nothing(ReviewStatus from, ReviewDecision decision)
    {
        var asset = InStatus(from);
        var revision = asset.Revision;
        Assert.Throws<ReviewTransitionException>(() => asset.Decide(decision, "rita", "reason", revision, Now));
        Assert.Equal((from, revision), (asset.ReviewStatus, asset.Revision));
    }

    [Theory]
    [InlineData(ReviewDecision.Reject, null)]
    [InlineData(ReviewDecision.Revoke, "   ")]
    [InlineData(ReviewDecision.RequestChanges, null)]
    public void Reject_revoke_and_request_changes_need_a_comment(ReviewDecision decision, string? comment)
    {
        var asset = InStatus(decision == ReviewDecision.Revoke ? ReviewStatus.Approved : ReviewStatus.Pending);
        Assert.Throws<ArgumentException>(() => asset.Decide(decision, "rita", comment, asset.Revision, Now));
    }

    [Fact]
    public void Comments_are_trimmed_bounded_and_free_of_control_characters()
    {
        var asset = InStatus(ReviewStatus.Pending);
        Assert.Throws<ArgumentException>(() => asset.Decide(ReviewDecision.Approve, "rita", new string('x', AssetReview.MaxCommentLength + 1), asset.Revision, Now));
        Assert.Throws<ArgumentException>(() => asset.Decide(ReviewDecision.Approve, "rita", "bell\a", asset.Revision, Now));
        var review = asset.Decide(ReviewDecision.Approve, "rita", "  looks good\nship it  ", asset.Revision, Now);
        Assert.Equal("looks good\nship it", review.Comment);
    }

    [Fact]
    public void A_stale_revision_or_an_inactive_asset_cannot_be_reviewed()
    {
        var asset = InStatus(ReviewStatus.Pending);
        Assert.Throws<RevisionMismatchException>(() => asset.Decide(ReviewDecision.Approve, "rita", null, asset.Revision - 1, Now));
        asset.MarkForDeletion(Now);
        Assert.Throws<ReviewTransitionException>(() => asset.Decide(ReviewDecision.Approve, "rita", null, asset.Revision, Now));
    }

    [Theory]
    [InlineData(CatalogRole.Viewer, false, false)]
    [InlineData(CatalogRole.Editor, true, false)]
    [InlineData(CatalogRole.Approver, true, true)]
    public void Approvers_are_editors_who_may_also_review(CatalogRole role, bool canEdit, bool canApprove) =>
        Assert.Equal((canEdit, canApprove), (role.CanEdit(), role.CanApprove()));

    [Fact]
    public void The_catalog_setting_reports_whether_it_changed()
    {
        Assert.False(_catalog.RequiresApproval);
        Assert.True(_catalog.SetRequiresApproval(true));
        Assert.False(_catalog.SetRequiresApproval(true));
        Assert.True(_catalog.RequiresApproval);
        Assert.False(_catalog.AllowSelfApproval); // the four-eyes rule is the default
        Assert.True(_catalog.SetAllowSelfApproval(true));
        Assert.False(_catalog.SetAllowSelfApproval(true));
    }

    [Theory]
    [InlineData(ReviewDecision.Approve, true)]
    [InlineData(ReviewDecision.RequestChanges, true)]
    [InlineData(ReviewDecision.Reopen, true)]
    [InlineData(ReviewDecision.Resubmit, false)]
    [InlineData(ReviewDecision.ApprovalDisabled, false)]
    public void Only_resubmitting_is_left_to_editors(ReviewDecision decision, bool approver) =>
        Assert.Equal(approver, AssetReviewRules.IsApproverDecision(decision));

    private Asset Processing()
    {
        var asset = Asset.Start(_catalog, "a.jpg", "image/jpeg", "erin", Now);
        asset.MarkStored(Sha, 3, Now);
        asset.BeginProcessing(Now);
        return asset;
    }

    private Asset InStatus(ReviewStatus status)
    {
        var asset = Processing();
        asset.Activate(Now, requiresApproval: status != ReviewStatus.NotRequired);
        switch (status)
        {
            case ReviewStatus.Approved:
                asset.Decide(ReviewDecision.Approve, "rita", null, asset.Revision, Now);
                break;
            case ReviewStatus.Rejected:
                asset.Decide(ReviewDecision.Reject, "rita", "no", asset.Revision, Now);
                break;
            case ReviewStatus.ChangesRequested:
                asset.Decide(ReviewDecision.RequestChanges, "rita", "crop", asset.Revision, Now);
                break;
        }

        Assert.Equal(status, asset.ReviewStatus);
        return asset;
    }
}
