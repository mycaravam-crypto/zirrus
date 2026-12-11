using System.Runtime.CompilerServices;
using Zirrus.Application;
using Zirrus.Application.Assets;
using Zirrus.Application.Audit;
using Zirrus.Application.Catalogs;
using Zirrus.Application.Identity;
using Zirrus.Application.Storage;
using Zirrus.Domain.Assets;
using Zirrus.Domain.Catalogs;

namespace Zirrus.Domain.Tests;

/// <summary>Asset read and metadata-edit use cases, and the reconciliation report, with in-memory ports.</summary>
public sealed class AssetUseCaseTests
{
    private const string Sha = "9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08";
    private static readonly DateTimeOffset Now = new(2026, 11, 26, 12, 0, 0, TimeSpan.Zero);
    private static readonly OrganizationContext Organization = new(Guid.NewGuid());

    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly Catalog _press = Catalog.Create(Organization.Id, "Press", Now);
    private readonly Roles _roles = new();
    private readonly Assets _assets = new();
    private readonly RecordingAudit _audit = new();
    private readonly Asset _active;
    private readonly Asset _pending;
    private readonly Asset _held;
    private readonly ReviewStore _reviews;

    public AssetUseCaseTests()
    {
        _roles.Catalogs.Add(_press.Id);
        _roles.Grants[("erin", _press.Id)] = CatalogRole.Editor;
        _roles.Grants[("victor", _press.Id)] = CatalogRole.Viewer;
        _active = Asset.Start(_press, "a.jpg", "image/jpeg", "erin", Now);
        _active.MarkStored(Sha, 3, Now);
        _active.BeginProcessing(Now);
        _active.Activate(Now);
        _pending = Asset.Start(_press, "b.jpg", "image/jpeg", "erin", Now);
        _roles.Grants[("rita", _press.Id)] = CatalogRole.Approver;
        _reviews = new ReviewStore(_assets);
        _held = Asset.Start(_press, "c.jpg", "image/jpeg", "erin", Now);
        _held.MarkStored(Sha, 3, Now);
        _held.BeginProcessing(Now);
        _held.Activate(Now, requiresApproval: true);
        _assets.Items.AddRange([_active, _pending]);
    }

    [Theory]
    [InlineData("victor", true, false)]
    [InlineData("erin", true, true)]
    [InlineData("admin", true, true)]
    [InlineData("oscar", false, false)]
    [InlineData(null, false, false)]
    public async Task Get_shows_active_assets_to_readers_and_pending_ones_to_editors(string? who, bool seesActive, bool seesPending)
    {
        var useCases = For(who);
        Assert.Equal(seesActive ? OperationStatus.Ok : OperationStatus.NotFound, (await useCases.GetAsync(_press.Id, _active.Id, Ct)).Status);
        Assert.Equal(seesPending ? OperationStatus.Ok : OperationStatus.NotFound, (await useCases.GetAsync(_press.Id, _pending.Id, Ct)).Status);
    }

    [Fact]
    public async Task Get_maps_the_asset()
    {
        var details = (await For("victor").GetAsync(_press.Id, _active.Id, Ct)).Value!;
        Assert.Equal((_active.Id, "active", Sha, 3L, _active.Revision), (details.Id, details.State, details.Sha256, details.SizeBytes, details.Revision));
        Assert.Equal(System.Text.Json.JsonValueKind.Object, details.Metadata.ValueKind);
    }

    [Fact]
    public async Task List_is_scoped_by_role_and_paged_with_a_cursor()
    {
        for (var i = 0; i < 3; i++)
        {
            var extra = Asset.Start(_press, $"x{i}.jpg", "image/jpeg", "erin", Now.AddMinutes(i + 1));
            _assets.Items.Add(extra);
        }

        var viewer = await For("victor").ListAsync(_press.Id, null, null, Ct);
        Assert.Equal([_active.Id], viewer.Value!.Items.Select(a => a.Id));
        Assert.Null(viewer.Value.NextCursor);

        var first = await For("erin").ListAsync(_press.Id, null, 3, Ct);
        Assert.Equal(["x2.jpg", "x1.jpg", "x0.jpg"], first.Value!.Items.Select(a => a.FileName));
        var second = await For("erin").ListAsync(_press.Id, first.Value.NextCursor, 3, Ct);
        Assert.Equal(2, second.Value!.Items.Count);
        Assert.Null(second.Value.NextCursor);
        Assert.Empty(first.Value.Items.Select(a => a.Id).Intersect(second.Value.Items.Select(a => a.Id)));
    }

    [Theory]
    [InlineData("oscar", null, null, OperationStatus.NotFound)]
    [InlineData("erin", "not-a-cursor", null, OperationStatus.Invalid)]
    [InlineData("erin", null, 0, OperationStatus.Invalid)]
    [InlineData("erin", null, 201, OperationStatus.Invalid)]
    public async Task List_rejects_outsiders_and_bad_paging(string who, string? cursor, int? limit, OperationStatus expected) =>
        Assert.Equal(expected, (await For(who).ListAsync(_press.Id, cursor, limit, Ct)).Status);

    [Theory]
    [InlineData("victor", OperationStatus.Ok)]
    [InlineData("erin", OperationStatus.Ok)]
    [InlineData("oscar", OperationStatus.NotFound)]
    public async Task Facets_follow_catalog_read_access(string who, OperationStatus expected)
    {
        var result = await For(who).FacetsAsync(_press.Id, new AssetSearchFilter(null, null, null), Ct);
        Assert.Equal(expected, result.Status);
        if (expected == OperationStatus.Ok)
        {
            Assert.Equal(1, result.Value!.Total); // the active asset only, never the pending one
        }
    }

    [Theory]
    [InlineData("""{"title":"Harbour"}""", OperationStatus.Ok)]
    [InlineData("""{"secret":"x"}""", OperationStatus.Invalid)]
    public async Task Metadata_filters_are_limited_to_schema_fields(string metadata, OperationStatus expected)
    {
        _assets.Schema = MetadataSchema.Create(_press, 1, [new("title", "Title", MetadataFieldType.Text)], Now);
        var filter = new AssetSearchFilter(null, null, metadata);
        Assert.Equal(expected, (await For("victor").ListAsync(_press.Id, null, null, Ct, filter)).Status);
        Assert.Equal(expected, (await For("victor").FacetsAsync(_press.Id, filter, Ct)).Status);
    }

    [Fact]
    public async Task Without_a_schema_any_valid_metadata_key_may_be_filtered() =>
        Assert.Equal(OperationStatus.Ok, (await For("victor").ListAsync(_press.Id, null, null, Ct, new AssetSearchFilter(null, null, """{"anything":1}"""))).Status);

    [Fact]
    public void Cursors_round_trip_and_reject_garbage()
    {
        var position = new AssetListPosition(Now, Guid.NewGuid());
        Assert.True(AssetListPosition.TryDecode(position.Encode(), out var decoded));
        Assert.Equal(position, decoded);
        Assert.False(AssetListPosition.TryDecode("", out _));
        Assert.False(AssetListPosition.TryDecode(new string('a', 101), out _));
        Assert.False(AssetListPosition.TryDecode("bm90OmFndWlk", out _)); // "not:aguid"
        Assert.False(AssetListPosition.TryDecode("%%%", out _));
    }

    [Fact]
    public void Rating_cursors_round_trip_and_keep_their_sort()
    {
        var position = new AssetListPosition(Now, Guid.NewGuid(), 4.333m);
        Assert.True(AssetListPosition.TryDecode(position.Encode(), out var decoded));
        Assert.Equal(position, decoded);
        Assert.Equal(AssetSort.Rating, decoded.Sort);
        Assert.Equal(AssetSort.Newest, new AssetListPosition(Now, Guid.NewGuid()).Sort);
        Assert.False(AssetListPosition.TryDecode(new AssetListPosition(Now, Guid.NewGuid(), 6m).Encode(), out _));
    }

    [Fact]
    public async Task A_cursor_from_another_sort_order_is_invalid()
    {
        var newest = new AssetListPosition(Now, Guid.NewGuid()).Encode();
        var rating = new AssetListPosition(Now, Guid.NewGuid(), 3m).Encode();
        Assert.Equal(OperationStatus.Invalid, (await For("victor").ListAsync(_press.Id, newest, null, Ct, sort: AssetSort.Rating)).Status);
        Assert.Equal(OperationStatus.Invalid, (await For("victor").ListAsync(_press.Id, rating, null, Ct)).Status);
        Assert.Equal(OperationStatus.Ok, (await For("victor").ListAsync(_press.Id, rating, null, Ct, sort: AssetSort.Rating)).Status);
        Assert.Equal(AssetSort.Rating, _assets.LastSort);
    }

    [Theory]
    [InlineData(0, OperationStatus.Invalid)]
    [InlineData(1, OperationStatus.Ok)]
    [InlineData(5, OperationStatus.Ok)]
    [InlineData(6, OperationStatus.Invalid)]
    public async Task Min_rating_filters_accept_one_to_five_stars(int minRating, OperationStatus expected)
    {
        var filter = new AssetSearchFilter(null, null, null, minRating);
        Assert.True(filter.HasCriteria);
        Assert.Equal(expected, (await For("victor").ListAsync(_press.Id, null, null, Ct, filter)).Status);
        Assert.Equal(expected, (await For("victor").FacetsAsync(_press.Id, filter, Ct)).Status);
    }

    [Theory]
    [InlineData(0, 0, null)]
    [InlineData(1, 4, 4.0)]
    [InlineData(3, 13, 4.333)]
    [InlineData(3, 14, 4.667)]
    [InlineData(8, 13, 1.625)]
    public void Averages_are_rounded_to_three_decimals_and_null_when_unrated(int count, int sum, double? expected) =>
        Assert.Equal(expected is null ? null : (decimal)expected, AssetRating.Average(count, sum));

    [Fact]
    public async Task Details_include_the_callers_own_rating()
    {
        _assets.Ratings[(_active.Id, "victor")] = 4;
        Assert.Equal(4, (await For("victor").GetAsync(_press.Id, _active.Id, Ct)).Value!.Rating.Mine);
        Assert.Null((await For("erin").GetAsync(_press.Id, _active.Id, Ct)).Value!.Rating.Mine);
    }

    [Theory]
    [InlineData("victor", 4, OperationStatus.Ok)]
    [InlineData("erin", 1, OperationStatus.Ok)]
    [InlineData("victor", 0, OperationStatus.Invalid)]
    [InlineData("victor", 6, OperationStatus.Invalid)]
    [InlineData("oscar", 4, OperationStatus.NotFound)]
    [InlineData(null, 4, OperationStatus.NotFound)]
    public async Task Readers_rate_with_one_to_five_stars(string? who, int stars, OperationStatus expected)
    {
        var store = new RatingStore();
        var result = await Rating(who, store).SetAsync(_press.Id, _active.Id, stars, Ct);
        Assert.Equal(expected, result.Status);
        if (expected == OperationStatus.Ok)
        {
            Assert.Equal((_active.Id, who!, (int?)stars), store.Writes.Single());
            Assert.Equal(new AuditEntry(AuditActions.RatingSet, who!, Organization.Id, _press.Id, _active.Id, $"stars={stars}"), _audit.Entries.Single());
        }
        else
        {
            Assert.Empty(store.Writes);
        }
    }

    [Fact]
    public async Task Clearing_a_rating_writes_null_and_stages_a_delete_event()
    {
        var store = new RatingStore();
        Assert.Equal(OperationStatus.Ok, (await Rating("victor", store).ClearAsync(_press.Id, _active.Id, Ct)).Status);
        Assert.Equal((_active.Id, "victor", (int?)null), store.Writes.Single());
        Assert.Equal(AuditActions.RatingDelete, _audit.Entries.Single().Action);
    }

    [Fact]
    public async Task Rating_an_asset_that_is_not_active_is_not_found()
    {
        var store = new RatingStore { Missing = true };
        Assert.Equal(OperationStatus.NotFound, (await Rating("erin", store).SetAsync(_press.Id, _pending.Id, 3, Ct)).Status);
    }

    [Theory]
    [InlineData("victor", false)]
    [InlineData("erin", true)]
    [InlineData("rita", true)]
    [InlineData("admin", true)]
    public async Task Assets_held_for_review_are_hidden_from_viewers_only(string who, bool sees)
    {
        _assets.Items.Add(_held);
        Assert.Equal(sees ? OperationStatus.Ok : OperationStatus.NotFound, (await For(who).GetAsync(_press.Id, _held.Id, Ct)).Status);
        var listed = (await For(who).ListAsync(_press.Id, null, null, Ct)).Value!.Items.Select(a => a.Id);
        Assert.Equal(sees, listed.Contains(_held.Id));
        Assert.Equal(sees ? AssetScope.All : AssetScope.Published, _assets.LastScope);
        var facets = (await For(who).FacetsAsync(_press.Id, new AssetSearchFilter(null, null, null), Ct)).Value!;
        Assert.Equal(sees ? 2 : 1, facets.Total); // the active asset, plus the held one for editors
        Assert.Equal("pending", (await For("erin").GetAsync(_press.Id, _held.Id, Ct)).Value!.ReviewStatus);
    }

    [Fact]
    public async Task Approvers_approve_with_the_current_revision_and_the_decision_is_audited()
    {
        _assets.Items.Add(_held);
        var result = await Review("rita").DecideAsync(_press.Id, _held.Id, ReviewDecision.Approve, " ok ", _held.Revision, Ct);
        Assert.Equal(OperationStatus.Ok, result.Status);
        Assert.Equal("approved", result.Value!.ReviewStatus);
        Assert.Equal((ReviewDecision.Approve, "rita", "ok"), (_reviews.Added.Single().Decision, _reviews.Added.Single().Subject, _reviews.Added.Single().Comment));
        var entry = _audit.Entries.Single();
        Assert.Equal((AuditActions.ReviewApprove, "rita", _held.Id, $"from=pending; to=approved; revision={_held.Revision}"), (entry.Action, entry.Actor, entry.ResourceId, entry.Detail));
        Assert.Equal(1, _assets.Saves);
        Assert.Equal(OperationStatus.Ok, (await For("victor").GetAsync(_press.Id, _held.Id, Ct)).Status); // now published
    }

    [Theory]
    [InlineData("erin", OperationStatus.Forbidden)] // editor, and the uploader
    [InlineData("victor", OperationStatus.NotFound)] // cannot see the held asset
    [InlineData("oscar", OperationStatus.NotFound)]
    [InlineData(null, OperationStatus.NotFound)]
    public async Task Only_approvers_and_administrators_decide(string? who, OperationStatus expected)
    {
        _assets.Items.Add(_held);
        Assert.Equal(expected, (await Review(who).DecideAsync(_press.Id, _held.Id, ReviewDecision.Approve, null, _held.Revision, Ct)).Status);
        Assert.Empty(_reviews.Added);
        Assert.Empty(_audit.Entries);
    }

    [Fact]
    public async Task Nobody_approves_their_own_upload_but_may_reject_it()
    {
        _assets.Items.Add(_held);
        var own = Asset.Start(_press, "own.jpg", "image/jpeg", "rita", Now);
        own.MarkStored(Sha, 3, Now);
        own.BeginProcessing(Now);
        own.Activate(Now, requiresApproval: true);
        _assets.Items.Add(own);
        var denied = await Review("rita").DecideAsync(_press.Id, own.Id, ReviewDecision.Approve, null, own.Revision, Ct);
        Assert.Equal((OperationStatus.Forbidden, ReviewStatus.Pending), (denied.Status, own.ReviewStatus));
        Assert.Equal(OperationStatus.Ok, (await Review("rita").DecideAsync(_press.Id, own.Id, ReviewDecision.Reject, "blurry", own.Revision, Ct)).Status);
        Assert.Equal(OperationStatus.Ok, (await Review("admin").DecideAsync(_press.Id, _held.Id, ReviewDecision.Approve, null, _held.Revision, Ct)).Status);
    }

    [Fact]
    public async Task Self_approval_is_allowed_only_when_the_catalog_allows_it()
    {
        var own = Asset.Start(_press, "own.jpg", "image/jpeg", "rita", Now);
        own.MarkStored(Sha, 3, Now);
        own.BeginProcessing(Now);
        own.Activate(Now, requiresApproval: true);
        _assets.Items.Add(own);
        _reviews.AllowSelfApproval = true;
        Assert.True((await For("rita").GetAsync(_press.Id, own.Id, Ct)).Value!.UploadedByYou);
        Assert.False((await For("erin").GetAsync(_press.Id, own.Id, Ct)).Value!.UploadedByYou);
        Assert.Equal(OperationStatus.Ok, (await Review("rita").DecideAsync(_press.Id, own.Id, ReviewDecision.Approve, null, own.Revision, Ct)).Status);
        Assert.Equal(ReviewStatus.Approved, own.ReviewStatus);
    }

    [Fact]
    public async Task Approvers_request_changes_and_editors_resubmit()
    {
        _assets.Items.Add(_held);
        Assert.Equal(OperationStatus.Forbidden, (await Review("erin").DecideAsync(_press.Id, _held.Id, ReviewDecision.RequestChanges, "crop", _held.Revision, Ct)).Status);
        Assert.Equal(OperationStatus.Invalid, (await Review("rita").DecideAsync(_press.Id, _held.Id, ReviewDecision.RequestChanges, null, _held.Revision, Ct)).Status);
        var asked = await Review("rita").DecideAsync(_press.Id, _held.Id, ReviewDecision.RequestChanges, "crop the logo", _held.Revision, Ct);
        Assert.Equal("changes-requested", asked.Value!.ReviewStatus);
        Assert.Empty((await Review("rita").QueueAsync(_press.Id, null, null, Ct)).Value!.Items); // back with the editors

        Assert.Equal(OperationStatus.NotFound, (await Review("victor").DecideAsync(_press.Id, _held.Id, ReviewDecision.Resubmit, null, _held.Revision, Ct)).Status);
        var resubmitted = await Review("erin").DecideAsync(_press.Id, _held.Id, ReviewDecision.Resubmit, null, _held.Revision, Ct);
        Assert.Equal((OperationStatus.Ok, "pending"), (resubmitted.Status, resubmitted.Value!.ReviewStatus));
        Assert.Equal([AuditActions.ReviewRequestChanges, AuditActions.ReviewResubmit], _audit.Entries.Select(e => e.Action));
    }

    [Fact]
    public async Task Revoke_and_reopen_are_audited_under_their_own_actions()
    {
        _assets.Items.Add(_held);
        var review = Review("rita");
        await review.DecideAsync(_press.Id, _held.Id, ReviewDecision.Reject, "blurry", _held.Revision, Ct);
        await review.DecideAsync(_press.Id, _held.Id, ReviewDecision.Reopen, null, _held.Revision, Ct);
        await review.DecideAsync(_press.Id, _held.Id, ReviewDecision.Approve, null, _held.Revision, Ct);
        await review.DecideAsync(_press.Id, _held.Id, ReviewDecision.Revoke, "rights", _held.Revision, Ct);
        Assert.Equal([AuditActions.ReviewReject, AuditActions.ReviewReopen, AuditActions.ReviewApprove, AuditActions.ReviewRevoke], _audit.Entries.Select(e => e.Action));
        Assert.Equal(ReviewStatus.Pending, _held.ReviewStatus);
    }

    [Theory]
    [InlineData("oscar")]
    [InlineData(null)]
    public async Task Outsiders_learn_nothing_from_history_or_queue(string? who)
    {
        _assets.Items.Add(_held);
        Assert.Equal(OperationStatus.NotFound, (await Review(who).HistoryAsync(_press.Id, _held.Id, Ct)).Status);
        Assert.Equal(OperationStatus.NotFound, (await Review(who).QueueAsync(_press.Id, null, null, Ct)).Status);
        Assert.Equal(OperationStatus.NotFound, (await Review(who).DecideAsync(_press.Id, _held.Id, ReviewDecision.Resubmit, null, _held.Revision, Ct)).Status);
    }

    [Fact]
    public async Task History_of_a_missing_or_held_asset_is_not_found_for_viewers()
    {
        _assets.Items.Add(_held);
        Assert.Equal(OperationStatus.NotFound, (await Review("victor").HistoryAsync(_press.Id, _held.Id, Ct)).Status);
        Assert.Equal(OperationStatus.NotFound, (await Review("erin").HistoryAsync(_press.Id, Guid.NewGuid(), Ct)).Status);
        Assert.Equal(OperationStatus.NotFound, (await Review("rita").DecideAsync(_press.Id, Guid.NewGuid(), ReviewDecision.Approve, null, 1, Ct)).Status);
    }

    [Fact]
    public async Task Viewers_cannot_resubmit_a_published_asset()
    {
        Assert.Equal(OperationStatus.Forbidden, (await Review("victor").DecideAsync(_press.Id, _active.Id, ReviewDecision.Resubmit, null, _active.Revision, Ct)).Status);
        Assert.Empty(_audit.Entries);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(201)]
    public async Task The_queue_rejects_limits_out_of_range(int limit) =>
        Assert.Equal(OperationStatus.Invalid, (await Review("rita").QueueAsync(_press.Id, null, limit, Ct)).Status);

    [Fact]
    public async Task The_queue_pages_with_a_cursor_and_rejects_foreign_cursors()
    {
        _assets.Items.Add(_held);
        var second = Asset.Start(_press, "d.jpg", "image/jpeg", "erin", Now);
        second.MarkStored(Sha, 3, Now);
        second.BeginProcessing(Now);
        second.Activate(Now.AddMinutes(1), requiresApproval: true);
        _assets.Items.Add(second);

        var first = (await Review("rita").QueueAsync(_press.Id, null, 1, Ct)).Value!;
        Assert.Single(first.Items);
        Assert.NotNull(first.NextCursor);
        var rest = await Review("rita").QueueAsync(_press.Id, first.NextCursor, 1, Ct);
        Assert.Equal(OperationStatus.Ok, rest.Status);

        Assert.Equal(OperationStatus.Invalid, (await Review("rita").QueueAsync(_press.Id, "not-a-cursor", null, Ct)).Status);
        var ratingCursor = new AssetListPosition(Now, Guid.NewGuid(), 4.5m).Encode();
        Assert.Equal(OperationStatus.Invalid, (await Review("rita").QueueAsync(_press.Id, ratingCursor, null, Ct)).Status);
    }

    [Theory]
    [InlineData("not-required", ReviewStatus.NotRequired)]
    [InlineData("changes-requested", ReviewStatus.ChangesRequested)]
    [InlineData("approved", ReviewStatus.Approved)]
    public void Review_status_names_round_trip(string name, ReviewStatus status)
    {
        Assert.True(ReviewStatusNames.TryParse(name, out var parsed));
        Assert.Equal((status, name), (parsed, ReviewStatusNames.Of(parsed)));
    }

    [Theory]
    [InlineData("maybe")]
    [InlineData("Pending")]
    [InlineData(null)]
    public void Unknown_review_status_names_are_refused(string? name) => Assert.False(ReviewStatusNames.TryParse(name, out _));

    [Theory]
    [InlineData(ReviewDecision.ApprovalDisabled, "approval-disabled")]
    [InlineData(ReviewDecision.RequestChanges, "request-changes")]
    [InlineData(ReviewDecision.Resubmit, "resubmit")]
    public void Decisions_have_kebab_case_names(ReviewDecision decision, string name) => Assert.Equal(name, ReviewStatusNames.Of(decision));

    [Theory]
    [InlineData("erin", OperationStatus.Ok)]
    [InlineData("rita", OperationStatus.Ok)]
    [InlineData("victor", OperationStatus.NotFound)]
    [InlineData("oscar", OperationStatus.NotFound)]
    public async Task Only_editors_download_an_asset_held_for_review(string who, OperationStatus expected)
    {
        _assets.Items.Add(_held);
        var original = await For(who).OpenOriginalAsync(_press.Id, _held.Id, null, Ct);
        Assert.Equal(expected, original.Status);
        if (original.Value is { } content)
        {
            Assert.Equal(("image/jpeg", "c.jpg"), (content.MediaType, content.FileName));
            await content.Read.DisposeAsync();
        }

        // No rendition exists yet: not found for everyone.
        Assert.Equal(OperationStatus.NotFound, (await For(who).OpenRenditionAsync(_press.Id, _held.Id, "thumbnail", Ct)).Status);
    }

    [Fact]
    public async Task Decision_errors_map_to_precondition_conflict_and_invalid()
    {
        _assets.Items.Add(_held);
        var review = Review("rita");
        Assert.Equal(OperationStatus.PreconditionFailed, (await review.DecideAsync(_press.Id, _held.Id, ReviewDecision.Approve, null, _held.Revision - 1, Ct)).Status);
        Assert.Equal(OperationStatus.Conflict, (await review.DecideAsync(_press.Id, _active.Id, ReviewDecision.Approve, null, _active.Revision, Ct)).Status);
        Assert.Equal(OperationStatus.Invalid, (await review.DecideAsync(_press.Id, _held.Id, ReviewDecision.Reject, null, _held.Revision, Ct)).Status);
        Assert.Equal(OperationStatus.Invalid, (await review.DecideAsync(_press.Id, _held.Id, ReviewDecision.ApprovalDisabled, null, _held.Revision, Ct)).Status);
        _assets.ConflictOnSave = true;
        Assert.Equal(OperationStatus.PreconditionFailed, (await review.DecideAsync(_press.Id, _held.Id, ReviewDecision.Approve, null, _held.Revision, Ct)).Status);
    }

    [Theory]
    [InlineData("erin", OperationStatus.Ok)]
    [InlineData("rita", OperationStatus.Ok)]
    [InlineData("victor", OperationStatus.Forbidden)]
    public async Task History_and_queue_are_for_editors(string who, OperationStatus expected)
    {
        _assets.Items.Add(_held);
        Assert.Equal(expected, (await Review(who).HistoryAsync(_press.Id, _active.Id, Ct)).Status);
        var queue = await Review(who).QueueAsync(_press.Id, null, null, Ct);
        Assert.Equal(expected, queue.Status);
        if (expected == OperationStatus.Ok)
        {
            Assert.Equal([_held.Id], queue.Value!.Items.Select(a => a.Id));
        }
    }

    [Fact]
    public async Task Viewers_cannot_rate_held_assets_but_editors_can()
    {
        _assets.Items.Add(_held);
        var store = new RatingStore();
        await Rating("victor", store).SetAsync(_press.Id, _held.Id, 3, Ct);
        await Rating("erin", store).SetAsync(_press.Id, _held.Id, 3, Ct);
        Assert.Equal([false, true], store.IncludeUnpublished);
    }

    [Fact]
    public async Task Get_of_an_unknown_asset_is_not_found() =>
        Assert.Equal(OperationStatus.NotFound, (await For("erin").GetAsync(_press.Id, Guid.NewGuid(), Ct)).Status);

    [Fact]
    public async Task Editors_update_metadata_with_the_current_revision()
    {
        var result = await For("erin").UpdateMetadataAsync(_press.Id, _active.Id, """{"title":"Harbour"}""", _active.Revision, Ct);
        Assert.Equal(OperationStatus.Ok, result.Status);
        Assert.Equal("Harbour", result.Value!.Metadata.GetProperty("title").GetString());
        Assert.Equal(1, _assets.Saves);
        var entry = Assert.Single(_audit.Entries);
        Assert.Equal((Application.Audit.AuditActions.MetadataUpdate, "erin", _press.Id, _active.Id), (entry.Action, entry.Actor, entry.CatalogId, entry.ResourceId));
    }

    [Fact]
    public async Task A_stale_revision_is_a_failed_precondition_and_nothing_is_saved()
    {
        var result = await For("erin").UpdateMetadataAsync(_press.Id, _active.Id, "{}", _active.Revision - 1, Ct);
        Assert.Equal(OperationStatus.PreconditionFailed, result.Status);
        Assert.Equal(0, _assets.Saves);
    }

    [Fact]
    public async Task A_concurrent_writer_detected_by_the_store_is_a_failed_precondition()
    {
        _assets.ConflictOnSave = true;
        var result = await For("erin").UpdateMetadataAsync(_press.Id, _active.Id, "{}", _active.Revision, Ct);
        Assert.Equal(OperationStatus.PreconditionFailed, result.Status);
    }

    [Fact]
    public async Task Viewers_cannot_edit_and_outsiders_do_not_learn_the_asset_exists()
    {
        Assert.Equal(OperationStatus.Forbidden, (await For("victor").UpdateMetadataAsync(_press.Id, _active.Id, "{}", _active.Revision, Ct)).Status);
        Assert.Equal(OperationStatus.NotFound, (await For("victor").UpdateMetadataAsync(_press.Id, _pending.Id, "{}", _pending.Revision, Ct)).Status);
        Assert.Equal(OperationStatus.NotFound, (await For("oscar").UpdateMetadataAsync(_press.Id, _active.Id, "{}", _active.Revision, Ct)).Status);
    }

    [Fact]
    public async Task Invalid_metadata_is_rejected() =>
        Assert.Equal(OperationStatus.Invalid, (await For("erin").UpdateMetadataAsync(_press.Id, _active.Id, "[1]", _active.Revision, Ct)).Status);

    [Fact]
    public async Task Configured_schema_rejects_invalid_edits_without_saving()
    {
        _assets.Schema = MetadataSchema.Create(_press, 1, [new("title", "Title", MetadataFieldType.Text, Required: true)], Now);
        var revision = _active.Revision;
        var result = await For("erin").UpdateMetadataAsync(_press.Id, _active.Id, "{}", revision, Ct);
        Assert.Equal(OperationStatus.Invalid, result.Status);
        Assert.Equal(revision, _active.Revision);
        Assert.Equal(0, _assets.Saves);
    }

    [Fact]
    public async Task Stale_revision_takes_precedence_over_invalid_metadata()
    {
        _assets.Schema = MetadataSchema.Create(_press, 1, [new("title", "Title", MetadataFieldType.Text, Required: true)], Now);
        var result = await For("erin").UpdateMetadataAsync(_press.Id, _active.Id, "{}", _active.Revision - 1, Ct);
        Assert.Equal(OperationStatus.PreconditionFailed, result.Status);
        Assert.Equal(0, _assets.Saves);
    }

    [Fact]
    public async Task Configured_schema_accepts_valid_edits()
    {
        _assets.Schema = MetadataSchema.Create(_press, 1, [new("title", "Title", MetadataFieldType.Text, Required: true)], Now);
        var result = await For("erin").UpdateMetadataAsync(_press.Id, _active.Id, """{"title":"Harbour"}""", _active.Revision, Ct);
        Assert.Equal(OperationStatus.Ok, result.Status);
        Assert.Equal(1, _assets.Saves);
    }

    [Fact]
    public async Task Assets_being_deleted_cannot_be_edited_by_anyone()
    {
        var deleting = Asset.Start(_press, "c.jpg", "image/jpeg", "erin", Now);
        deleting.Fail("upload: aborted", Now);
        deleting.MarkForDeletion(Now);
        _assets.Items.Add(deleting);
        Assert.Equal(OperationStatus.NotFound, (await For("erin").UpdateMetadataAsync(_press.Id, deleting.Id, "{}", deleting.Revision, Ct)).Status);
    }

    [Fact]
    public async Task Reconciliation_reports_every_category_and_caps_listed_items()
    {
        var ok = BlobKey.Parse("originals/ok");
        var gone = BlobKey.Parse("originals/gone");
        var resized = BlobKey.Parse("originals/resized");
        var inventory = new Inventory
        {
            Expected =
            [
                new(Guid.NewGuid(), ok, 10, "original", AssetState.Active),
                new(Guid.NewGuid(), gone, 10, "original", AssetState.Active),
                new(Guid.NewGuid(), BlobKey.Parse("originals/gone2"), null, "thumbnail", AssetState.Active),
                new(Guid.NewGuid(), resized, 10, "original", AssetState.Quarantined),
                new(Guid.NewGuid(), BlobKey.Parse("originals/unknown-size"), null, "original", AssetState.Processing),
            ],
            Stale = [new(Guid.NewGuid(), AssetState.Uploading, Now.AddDays(-1))],
            Leases = [new("job", "worker-1", Now.AddMinutes(-5))],
        };
        var store = new Blobs();
        store.Sizes[ok] = 10;
        store.Sizes[resized] = 11;
        store.Sizes[BlobKey.Parse("originals/unknown-size")] = 5;
        store.Temporaries.Add(new TemporaryBlob("old.part", 7, Now.AddDays(-2)));
        store.Temporaries.Add(new TemporaryBlob("fresh.part", 7, Now));

        var report = await new ReconcileStorage(inventory, store, new FixedTime(Now)).RunAsync(new ReconciliationOptions(TimeSpan.FromHours(1), MaxItemsPerCategory: 1), Ct);

        Assert.Equal(5, report.CheckedBlobs);
        Assert.Equal(2, report.MissingBlobs.Count);
        Assert.Equal([gone], report.MissingBlobs.Items.Select(b => b.Key));
        Assert.Equal([resized], report.SizeMismatches.Items.Select(b => b.Key));
        Assert.Equal(["old.part"], report.OrphanTemporaries.Items.Select(t => t.Name));
        Assert.Equal((1, 1), (report.StaleTransitions.Count, report.ExpiredLeases.Count));
        Assert.Equal(Now - TimeSpan.FromHours(1), inventory.StaleCutoff);
        Assert.False(report.IsClean);
        Assert.Equal(0, store.Deletes); // report only
    }

    [Fact]
    public async Task Reconciliation_of_a_consistent_store_is_clean()
    {
        var report = await new ReconcileStorage(new Inventory(), new Blobs(), new FixedTime(Now)).RunAsync(ReconciliationOptions.Default, Ct);
        Assert.True(report.IsClean);
        Assert.Equal(Now, report.StartedAt);
    }

    private AssetUseCases For(string? who)
    {
        CurrentUser? user = who switch
        {
            null => null,
            "admin" => new CurrentUser("alice", "Alice", IsOrganizationAdmin: true),
            _ => new CurrentUser(who, who, IsOrganizationAdmin: false),
        };
        return new AssetUseCases(_assets, new CatalogAccess(_roles, new StaticUser(user), Organization), new FixedTime(Now), new Blobs(), _audit);
    }

    private ReviewAsset Review(string? who) =>
        new(_assets, _reviews, Access(who), new FixedTime(Now.AddHours(1)), _audit);

    private CatalogAccess Access(string? who) => new(_roles, new StaticUser(who switch
    {
        null => null,
        "admin" => new CurrentUser("alice", "Alice", IsOrganizationAdmin: true),
        _ => new CurrentUser(who, who, IsOrganizationAdmin: false),
    }), Organization);

    private sealed class ReviewStore(Assets assets) : IAssetReviewStore
    {
        public List<AssetReview> Added { get; } = [];

        public bool AllowSelfApproval { get; set; }

        public void Add(AssetReview review) => Added.Add(review);

        public Task<bool> AllowsSelfApprovalAsync(Guid catalogId, CancellationToken cancellationToken) => Task.FromResult(AllowSelfApproval);

        public Task<IReadOnlyList<AssetReview>> ListAsync(Guid assetId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<AssetReview>>(Added.Where(r => r.AssetId == assetId).Reverse().ToList());

        public Task<IReadOnlyList<AssetListRow>> QueueAsync(Guid catalogId, AssetListPosition? after, int limit, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<AssetListRow>>(assets.Items
                .Where(a => a.CatalogId == catalogId && a.State == AssetState.Active && a.ReviewStatus == ReviewStatus.Pending)
                .Select(a => new AssetListRow(AssetSummaryOf(a), new AssetListPosition(a.ReviewChangedAt, a.Id))).Take(limit).ToList());

        private static AssetSummary AssetSummaryOf(Asset a) =>
            new(a.Id, a.FileName, a.MediaType, a.SizeBytes, a.State.ToString().ToLowerInvariant(), a.StatusReason, a.CreatedAt, a.UpdatedAt, RatingSummary.From(0, 0), ReviewStatusNames.Of(a.ReviewStatus));
    }

    private RateAsset Rating(string? who, RatingStore store) =>
        new(store, new CatalogAccess(_roles, new StaticUser(who is null ? null : new CurrentUser(who, who, IsOrganizationAdmin: false)), Organization), new FixedTime(Now), _audit);

    private sealed class RatingStore : IAssetRatingStore
    {
        public List<(Guid Asset, string Subject, int? Stars)> Writes { get; } = [];

        public List<bool> IncludeUnpublished { get; } = [];

        public bool Missing { get; init; }

        public Task<RatingWrite?> WriteAsync(Guid catalogId, Guid assetId, string subject, int? stars, bool includeUnpublished, DateTimeOffset now, CancellationToken cancellationToken)
        {
            IncludeUnpublished.Add(includeUnpublished);
            if (Missing)
            {
                return Task.FromResult<RatingWrite?>(null);
            }

            Writes.Add((assetId, subject, stars));
            return Task.FromResult<RatingWrite?>(new RatingWrite(RatingSummary.From(stars is null ? 0 : 1, stars ?? 0, stars), Changed: true));
        }
    }

    private sealed class Roles : ICatalogReader
    {
        public HashSet<Guid> Catalogs { get; } = [];

        public Dictionary<(string, Guid), CatalogRole> Grants { get; } = [];

        public Task<IReadOnlyList<(Guid Id, string Name, DateTimeOffset CreatedAt, CatalogRole? Role, bool RequiresApproval, bool AllowSelfApproval)>> ListAsync(Guid organizationId, string? subject, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<CatalogRole?> FindRoleAsync(Guid organizationId, Guid catalogId, string subject, CancellationToken cancellationToken) =>
            Task.FromResult(Grants.TryGetValue((subject, catalogId), out var role) ? role : (CatalogRole?)null);

        public Task<bool> ExistsAsync(Guid organizationId, Guid catalogId, CancellationToken cancellationToken) =>
            Task.FromResult(Catalogs.Contains(catalogId));
    }

    private sealed class Assets : IAssetStore
    {
        public List<Asset> Items { get; } = [];

        public int Saves { get; private set; }

        public bool ConflictOnSave { get; set; }

        public Task<Asset?> FindAsync(Guid catalogId, Guid assetId, CancellationToken cancellationToken) =>
            Task.FromResult(Items.SingleOrDefault(a => a.CatalogId == catalogId && a.Id == assetId));

        public MetadataSchema? Schema { get; set; }

        public Task<MetadataSchema?> FindMetadataSchemaAsync(Guid organizationId, Guid catalogId, CancellationToken cancellationToken) =>
            Task.FromResult(Schema is { } schema && schema.OrganizationId == organizationId && schema.CatalogId == catalogId ? schema : null);

        public Task<Rendition?> FindRenditionAsync(Guid assetId, string kind, CancellationToken cancellationToken) =>
            Task.FromResult<Rendition?>(null);

        public AssetSort? LastSort { get; private set; }

        public Dictionary<(Guid Asset, string Subject), int> Ratings { get; } = [];

        public AssetScope? LastScope { get; private set; }

        public Task<IReadOnlyList<AssetListRow>> ListAsync(Guid catalogId, AssetScope scope, AssetListPosition? after, int limit, CancellationToken cancellationToken, AssetSearchFilter? filter = null, AssetSort sort = AssetSort.Newest)
        {
            LastSort = sort;
            LastScope = scope;
            return Task.FromResult<IReadOnlyList<AssetListRow>>(Items
                .Where(a => a.CatalogId == catalogId && InScope(a, scope))
                .Where(a => after is not { } p || a.CreatedAt < p.CreatedAt || (a.CreatedAt == p.CreatedAt && a.Id.CompareTo(p.Id) < 0))
                .OrderByDescending(a => a.CreatedAt).ThenByDescending(a => a.Id).Take(limit)
                .Select(a => new AssetListRow(
                    new AssetSummary(a.Id, a.FileName, a.MediaType, a.SizeBytes, a.State.ToString().ToLowerInvariant(), a.StatusReason, a.CreatedAt, a.UpdatedAt, RatingSummary.From(0, 0), ReviewStatusNames.Of(a.ReviewStatus)),
                    new AssetListPosition(a.CreatedAt, a.Id, sort == AssetSort.Rating ? 0m : null)))
                .ToList());
        }

        public Task<int?> FindRatingAsync(Guid assetId, string subject, CancellationToken cancellationToken) =>
            Task.FromResult(Ratings.TryGetValue((assetId, subject), out var stars) ? stars : (int?)null);

        public Task<AssetFacets> FacetsAsync(Guid catalogId, AssetScope scope, AssetSearchFilter filter, CancellationToken cancellationToken) =>
            Task.FromResult(new AssetFacets(Items.Count(a => a.CatalogId == catalogId && InScope(a, scope == AssetScope.All ? AssetScope.Active : scope)), []));

        private static bool InScope(Asset asset, AssetScope scope) => scope switch
        {
            AssetScope.Published => asset.IsPublished,
            AssetScope.Active => asset.State == AssetState.Active,
            _ => true,
        };

        public Task<bool> TrySaveChangesAsync(CancellationToken cancellationToken)
        {
            Saves++;
            return Task.FromResult(!ConflictOnSave);
        }
    }

    private sealed class Inventory : IStorageInventory
    {
        public List<ExpectedBlob> Expected { get; init; } = [];

        public List<StaleAsset> Stale { get; init; } = [];

        public List<ExpiredLease> Leases { get; init; } = [];

        public DateTimeOffset StaleCutoff { get; private set; }

        public async IAsyncEnumerable<ExpectedBlob> ListExpectedBlobsAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            foreach (var blob in Expected)
            {
                yield return blob;
            }

            await Task.CompletedTask;
        }

        public Task<IReadOnlyList<StaleAsset>> ListStaleAsync(DateTimeOffset changedBefore, int limit, CancellationToken cancellationToken)
        {
            StaleCutoff = changedBefore;
            return Task.FromResult<IReadOnlyList<StaleAsset>>(Stale.Take(limit).ToList());
        }

        public Task<IReadOnlyList<ExpiredLease>> ListExpiredLeasesAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ExpiredLease>>(Leases.Take(limit).ToList());
    }

    private sealed class Blobs : IBlobStore
    {
        public Dictionary<BlobKey, long> Sizes { get; } = [];

        public List<TemporaryBlob> Temporaries { get; } = [];

        public int Deletes { get; private set; }

        public Task<StoredBlob> PutAsync(BlobKey key, Stream content, string? expectedSha256, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<BlobRead?> OpenAsync(BlobKey key, ByteRange? range, CancellationToken cancellationToken) =>
            Task.FromResult<BlobRead?>(new BlobRead(new MemoryStream([1, 2, 3]), 0, 3, 3));

        public Task<BlobInfo?> StatAsync(BlobKey key, CancellationToken cancellationToken) =>
            Task.FromResult(Sizes.TryGetValue(key, out var size) ? new BlobInfo(key, size, Now) : null);

        public Task<bool> DeleteAsync(BlobKey key, CancellationToken cancellationToken)
        {
            Deletes++;
            return Task.FromResult(false);
        }

        public async IAsyncEnumerable<TemporaryBlob> ListTemporaryAsync(DateTimeOffset olderThan, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            foreach (var t in Temporaries.Where(t => t.LastModified < olderThan))
            {
                yield return t;
            }

            await Task.CompletedTask;
        }
    }

    private sealed class StaticUser(CurrentUser? user) : ICurrentUserAccessor
    {
        public CurrentUser? User { get; } = user;
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
