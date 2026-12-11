using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Zirrus.Application.Audit;
using Zirrus.Domain.Assets;
using Zirrus.Domain.Catalogs;
using Zirrus.Infrastructure.Audit;

namespace Zirrus.Api.Tests;

/// <summary>
/// ADR 0013 phases 2 and 3 on PostgreSQL: assets held for review never reach viewers by any route,
/// approvers decide with If-Match, the four-eyes rule holds unless the catalog allows self-approval,
/// changes can be requested and resubmitted, decisions are recorded and audited, and turning approval
/// off publishes held assets.
/// </summary>
/// <param name="fixture">Database and API.</param>
public sealed class ApprovalTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    [Fact]
    public async Task Held_assets_never_reach_viewers_in_results_counts_searches_or_ratings()
    {
        var catalog = await Seed.CatalogAsync(fixture, ("erin", CatalogRole.Editor), ("victor", CatalogRole.Viewer));
        var published = await SeedAsync(catalog, ReviewStatus.NotRequired);
        var approved = await SeedAsync(catalog, ReviewStatus.Approved);
        var hidden = new[]
        {
            await SeedAsync(catalog, ReviewStatus.Pending),
            await SeedAsync(catalog, ReviewStatus.Rejected),
            await SeedAsync(catalog, ReviewStatus.ChangesRequested),
        };
        var path = $"/api/v1/catalogs/{catalog.Id}/assets";
        using var victor = fixture.Api.ClientAs("victor");
        using var erin = fixture.Api.ClientAs("erin");

        Assert.Equal([published.Id, approved.Id], await IdsAsync(victor, path));
        Assert.Equal([published.Id, approved.Id], await IdsAsync(victor, $"{path}?q=lighthouse"));
        Assert.Equal(2, (await victor.GetFromJsonAsync<JsonElement>(Url($"{path}/facets?q=lighthouse"), Api.Ct)).GetProperty("total").GetInt32());

        // Asking for a hidden status as a viewer finds nothing, in results and counts.
        Assert.Empty(await IdsAsync(victor, $"{path}?reviewStatus=pending"));
        Assert.Equal(0, (await victor.GetFromJsonAsync<JsonElement>(Url($"{path}/facets?reviewStatus=pending"), Api.Ct)).GetProperty("total").GetInt32());

        foreach (var asset in hidden)
        {
            foreach (var route in new[] { "", "/content", "/renditions/thumbnail" })
            {
                using var response = await victor.GetAsync(Url($"{path}/{asset.Id}{route}"), Api.Ct);
                Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            }

            using var rated = await Api.SendAsync(victor, HttpMethod.Put, $"{path}/{asset.Id}/rating", new { stars = 5 });
            Assert.Equal(HttpStatusCode.NotFound, rated.StatusCode);
        }

        // Editors see everything, and can filter by review status.
        Assert.Equal(5, (await IdsAsync(erin, path)).Count);
        Assert.Equal([hidden[0].Id], await IdsAsync(erin, $"{path}?reviewStatus=pending"));
        Assert.Equal(5, (await erin.GetFromJsonAsync<JsonElement>(Url($"{path}/facets"), Api.Ct)).GetProperty("total").GetInt32());
        var details = await erin.GetFromJsonAsync<JsonElement>(Url($"{path}/{hidden[0].Id}"), Api.Ct);
        Assert.Equal("pending", details.GetProperty("reviewStatus").GetString());
        using var badStatus = await erin.GetAsync(Url($"{path}?reviewStatus=maybe"), Api.Ct);
        Assert.Equal(HttpStatusCode.BadRequest, badStatus.StatusCode);
    }

    [Fact]
    public async Task Approvers_decide_with_if_match_and_every_decision_is_recorded()
    {
        var catalog = await Seed.CatalogAsync(fixture, ("erin", CatalogRole.Editor), ("rita", CatalogRole.Approver), ("victor", CatalogRole.Viewer));
        var held = await SeedAsync(catalog, ReviewStatus.Pending);
        var path = $"/api/v1/catalogs/{catalog.Id}/assets/{held.Id}";
        using var rita = fixture.Api.ClientAs("rita");
        using var erin = fixture.Api.ClientAs("erin");
        using var victor = fixture.Api.ClientAs("victor");
        using var alice = fixture.Api.ClientAs("alice,admin");

        // The queue lists it; editors may read it, viewers may not.
        var queue = await erin.GetFromJsonAsync<JsonElement>(Url($"/api/v1/catalogs/{catalog.Id}/review-queue"), Api.Ct);
        Assert.Equal(held.Id, Assert.Single(queue.GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());
        using (var denied = await victor.GetAsync(Url($"/api/v1/catalogs/{catalog.Id}/review-queue"), Api.Ct))
        {
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        }

        // Editors cannot decide; the uploader (erin) could not approve even as an approver; If-Match is required.
        Assert.Equal(HttpStatusCode.Forbidden, (await DecideAsync(erin, path, "approve", held.Revision)).StatusCode);
        Assert.Equal(HttpStatusCode.PreconditionRequired, (await DecideAsync(rita, path, "approve", null)).StatusCode);
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await DecideAsync(rita, path, "approve", held.Revision - 1)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await DecideAsync(rita, path, "reject", held.Revision)).StatusCode); // no comment
        Assert.Equal(HttpStatusCode.BadRequest, (await DecideAsync(rita, path, "approval-disabled", held.Revision)).StatusCode);

        var revision = held.Revision;
        using (var approved = await DecideAsync(rita, path, "approve", revision, "fine"))
        {
            Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
            Assert.Equal($"\"{revision + 1}\"", approved.Headers.ETag?.Tag);
            Assert.Equal("approved", (await approved.Content.ReadFromJsonAsync<JsonElement>(Api.Ct)).GetProperty("reviewStatus").GetString());
        }

        Assert.Equal(HttpStatusCode.OK, (await victor.GetAsync(Url(path), Api.Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await DecideAsync(rita, path, "approve", revision + 1)).StatusCode); // already approved

        // A rights issue: the administrator revokes, the asset disappears for viewers again.
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(alice, path, "revoke", revision + 1, "model release missing")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await victor.GetAsync(Url(path), Api.Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(rita, path, "reject", revision + 2, "no release")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(rita, path, "reopen", revision + 3)).StatusCode);

        var history = await erin.GetFromJsonAsync<JsonElement>(Url($"{path}/reviews"), Api.Ct);
        Assert.Equal(
            [("reopen", "rejected", "pending", "rita", (string?)null), ("reject", "pending", "rejected", "rita", "no release"),
             ("revoke", "approved", "pending", "alice", "model release missing"), ("approve", "pending", "approved", "rita", "fine")],
            history.EnumerateArray().Select(e => (e.GetProperty("decision").GetString(), e.GetProperty("from").GetString(), e.GetProperty("to").GetString(),
                e.GetProperty("subject").GetString(), e.GetProperty("comment").GetString())));
        using (var viewerHistory = await victor.GetAsync(Url($"{path}/reviews"), Api.Ct))
        {
            Assert.Equal(HttpStatusCode.NotFound, viewerHistory.StatusCode); // held again: not visible to viewers at all
        }

        await using var db = fixture.CreateContext();
        var actions = await db.Set<AuditEvent>().AsNoTracking().Where(e => e.ResourceId == held.Id && e.Action.StartsWith("asset.review"))
            .OrderBy(e => e.Seq).Select(e => e.Action).ToListAsync(Api.Ct);
        Assert.Equal([AuditActions.ReviewApprove, AuditActions.ReviewRevoke, AuditActions.ReviewReject, AuditActions.ReviewReopen], actions);
    }

    [Fact]
    public async Task The_uploader_cannot_approve_their_own_asset_even_as_approver()
    {
        var catalog = await Seed.CatalogAsync(fixture, ("erin", CatalogRole.Approver), ("rita", CatalogRole.Approver));
        var held = await SeedAsync(catalog, ReviewStatus.Pending); // uploaded by erin
        var path = $"/api/v1/catalogs/{catalog.Id}/assets/{held.Id}";
        using var erin = fixture.Api.ClientAs("erin");
        using var rita = fixture.Api.ClientAs("rita");
        Assert.Equal(HttpStatusCode.Forbidden, (await DecideAsync(erin, path, "approve", held.Revision)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(rita, path, "approve", held.Revision)).StatusCode);
    }

    [Fact]
    public async Task Turning_approval_off_publishes_held_assets_and_records_it()
    {
        var catalog = await Seed.CatalogAsync(fixture, ("victor", CatalogRole.Viewer), ("erin", CatalogRole.Editor));
        using var alice = fixture.Api.ClientAs("alice,admin");
        using var erin = fixture.Api.ClientAs("erin");
        using var victor = fixture.Api.ClientAs("victor");
        var catalogPath = $"/api/v1/catalogs/{catalog.Id}";

        Assert.Equal(HttpStatusCode.Forbidden, (await Api.SendAsync(erin, HttpMethod.Patch, catalogPath, new { requiresApproval = true })).StatusCode);
        using (var on = await Api.SendAsync(alice, HttpMethod.Patch, catalogPath, new { requiresApproval = true }))
        {
            Assert.Equal(HttpStatusCode.OK, on.StatusCode);
            Assert.True((await on.Content.ReadFromJsonAsync<JsonElement>(Api.Ct)).GetProperty("requiresApproval").GetBoolean());
        }

        var listed = await victor.GetFromJsonAsync<JsonElement>(Url("/api/v1/catalogs"), Api.Ct);
        Assert.True(listed.EnumerateArray().Single(c => c.GetProperty("id").GetGuid() == catalog.Id).GetProperty("requiresApproval").GetBoolean());

        var pending = await SeedAsync(catalog, ReviewStatus.Pending);
        var changes = await SeedAsync(catalog, ReviewStatus.ChangesRequested);
        var rejected = await SeedAsync(catalog, ReviewStatus.Rejected);
        Assert.Empty(await IdsAsync(victor, $"{catalogPath}/assets"));

        using (var off = await Api.SendAsync(alice, HttpMethod.Patch, catalogPath, new { requiresApproval = false }))
        {
            Assert.Equal(HttpStatusCode.OK, off.StatusCode);
            Assert.Equal(2, (await off.Content.ReadFromJsonAsync<JsonElement>(Api.Ct)).GetProperty("publishedAssets").GetInt32());
        }

        Assert.Equal(new[] { pending.Id, changes.Id }.Order(), (await IdsAsync(victor, $"{catalogPath}/assets")).Order());
        await using var db = fixture.CreateContext();
        var rows = await db.AssetReviews.AsNoTracking().Where(r => r.CatalogId == catalog.Id).ToListAsync(Api.Ct);
        Assert.Equal(2, rows.Count);
        Assert.All(rows, r => Assert.Equal((ReviewDecision.ApprovalDisabled, ReviewStatus.Approved, "system"), (r.Decision, r.ToStatus, r.Subject)));
        var stored = await db.Assets.AsNoTracking().Where(a => a.CatalogId == catalog.Id).ToDictionaryAsync(a => a.Id, Api.Ct);
        Assert.Equal(pending.Revision + 1, stored[pending.Id].Revision); // open decisions fail their If-Match
        Assert.Equal(ReviewStatus.Rejected, stored[rejected.Id].ReviewStatus);
        var events = await db.Set<AuditEvent>().AsNoTracking().Where(e => e.CatalogId == catalog.Id && e.Action == AuditActions.CatalogApprovalUpdate)
            .OrderBy(e => e.Seq).Select(e => e.Detail).ToListAsync(Api.Ct);
        Assert.Equal(["requires_approval=true", "requires_approval=false"], events);
    }

    [Fact]
    public async Task Approvers_request_changes_and_editors_resubmit_with_if_match()
    {
        var catalog = await Seed.CatalogAsync(fixture, ("erin", CatalogRole.Editor), ("rita", CatalogRole.Approver), ("victor", CatalogRole.Viewer));
        var held = await SeedAsync(catalog, ReviewStatus.Pending);
        var path = $"/api/v1/catalogs/{catalog.Id}/assets/{held.Id}";
        var queuePath = $"/api/v1/catalogs/{catalog.Id}/review-queue";
        using var rita = fixture.Api.ClientAs("rita");
        using var erin = fixture.Api.ClientAs("erin");
        using var victor = fixture.Api.ClientAs("victor");

        Assert.Equal(HttpStatusCode.BadRequest, (await DecideAsync(rita, path, "request-changes", held.Revision)).StatusCode); // no comment
        Assert.Equal(HttpStatusCode.Forbidden, (await DecideAsync(erin, path, "request-changes", held.Revision, "crop")).StatusCode);
        using (var asked = await DecideAsync(rita, path, "request-changes", held.Revision, "crop the logo"))
        {
            Assert.Equal(HttpStatusCode.OK, asked.StatusCode);
            Assert.Equal("changes-requested", (await asked.Content.ReadFromJsonAsync<JsonElement>(Api.Ct)).GetProperty("reviewStatus").GetString());
        }

        Assert.Empty((await rita.GetFromJsonAsync<JsonElement>(Url(queuePath), Api.Ct)).GetProperty("items").EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await victor.GetAsync(Url(path), Api.Ct)).StatusCode);

        Assert.Equal(HttpStatusCode.NotFound, (await ResubmitAsync(victor, path, held.Revision + 1)).StatusCode);
        Assert.Equal(HttpStatusCode.PreconditionRequired, (await ResubmitAsync(erin, path, null)).StatusCode);
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await ResubmitAsync(erin, path, held.Revision)).StatusCode);
        using (var resubmitted = await ResubmitAsync(erin, path, held.Revision + 1))
        {
            Assert.Equal(HttpStatusCode.OK, resubmitted.StatusCode);
            Assert.Equal("pending", (await resubmitted.Content.ReadFromJsonAsync<JsonElement>(Api.Ct)).GetProperty("reviewStatus").GetString());
        }

        Assert.Equal(HttpStatusCode.Conflict, (await ResubmitAsync(erin, path, held.Revision + 2)).StatusCode); // already pending
        Assert.Single((await rita.GetFromJsonAsync<JsonElement>(Url(queuePath), Api.Ct)).GetProperty("items").EnumerateArray());

        var history = await erin.GetFromJsonAsync<JsonElement>(Url($"{path}/reviews"), Api.Ct);
        Assert.Equal(
            [("resubmit", "changes-requested", "pending", "erin"), ("request-changes", "pending", "changes-requested", "rita")],
            history.EnumerateArray().Select(e => (e.GetProperty("decision").GetString(), e.GetProperty("from").GetString(), e.GetProperty("to").GetString(),
                e.GetProperty("subject").GetString())));
        await using var db = fixture.CreateContext();
        var actions = await db.Set<AuditEvent>().AsNoTracking().Where(e => e.ResourceId == held.Id && e.Action.StartsWith("asset.review"))
            .OrderBy(e => e.Seq).Select(e => e.Action).ToListAsync(Api.Ct);
        Assert.Equal([AuditActions.ReviewRequestChanges, AuditActions.ReviewResubmit], actions);
    }

    [Fact]
    public async Task Self_approval_is_off_by_default_and_administrators_can_allow_it()
    {
        var catalog = await Seed.CatalogAsync(fixture, ("erin", CatalogRole.Approver));
        var held = await SeedAsync(catalog, ReviewStatus.Pending); // uploaded by erin
        var path = $"/api/v1/catalogs/{catalog.Id}/assets/{held.Id}";
        var catalogPath = $"/api/v1/catalogs/{catalog.Id}";
        using var erin = fixture.Api.ClientAs("erin");
        using var alice = fixture.Api.ClientAs("alice,admin");

        var listed = await erin.GetFromJsonAsync<JsonElement>(Url("/api/v1/catalogs"), Api.Ct);
        Assert.False(listed.EnumerateArray().Single(c => c.GetProperty("id").GetGuid() == catalog.Id).GetProperty("allowSelfApproval").GetBoolean());
        var asErin = await erin.GetFromJsonAsync<JsonElement>(Url(path), Api.Ct);
        Assert.True(asErin.GetProperty("uploadedByYou").GetBoolean());
        Assert.False(asErin.TryGetProperty("createdBy", out _)); // the uploader's identity is not exposed
        Assert.False((await alice.GetFromJsonAsync<JsonElement>(Url(path), Api.Ct)).GetProperty("uploadedByYou").GetBoolean());
        Assert.Equal(HttpStatusCode.Forbidden, (await DecideAsync(erin, path, "approve", held.Revision)).StatusCode);

        Assert.Equal(HttpStatusCode.BadRequest, (await Api.SendAsync(alice, HttpMethod.Patch, catalogPath, new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Api.SendAsync(erin, HttpMethod.Patch, catalogPath, new { allowSelfApproval = true })).StatusCode);
        using (var allowed = await Api.SendAsync(alice, HttpMethod.Patch, catalogPath, new { allowSelfApproval = true }))
        {
            Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
            var body = await allowed.Content.ReadFromJsonAsync<JsonElement>(Api.Ct);
            Assert.Equal((true, false, 0), (body.GetProperty("allowSelfApproval").GetBoolean(), body.GetProperty("requiresApproval").GetBoolean(),
                body.GetProperty("publishedAssets").GetInt32())); // changing only self-approval publishes nothing
        }

        Assert.Equal(HttpStatusCode.NotFound, (await fixture.Api.ClientAs("victor").GetAsync(Url(path), Api.Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(erin, path, "approve", held.Revision)).StatusCode);

        await using var db = fixture.CreateContext();
        var events = await db.Set<AuditEvent>().AsNoTracking().Where(e => e.CatalogId == catalog.Id && e.Action.StartsWith("catalog."))
            .Select(e => e.Action + ":" + e.Detail).ToListAsync(Api.Ct);
        Assert.Equal([$"{AuditActions.CatalogSelfApprovalUpdate}:allow_self_approval=true"], events);
    }

    [Fact]
    public async Task Approvers_can_be_granted_and_are_reported_as_such()
    {
        var catalog = await Seed.CatalogAsync(fixture);
        using var alice = fixture.Api.ClientAs("alice,admin");
        using var granted = await Api.SendAsync(alice, HttpMethod.Put, $"/api/v1/catalogs/{catalog.Id}/members/rita", new { role = "approver" });
        Assert.Equal(HttpStatusCode.OK, granted.StatusCode);
        Assert.Equal("approver", (await granted.Content.ReadFromJsonAsync<JsonElement>(Api.Ct)).GetProperty("role").GetString());
        using var rita = fixture.Api.ClientAs("rita");
        var listed = await rita.GetFromJsonAsync<JsonElement>(Url("/api/v1/catalogs"), Api.Ct);
        Assert.Equal("approver", listed.EnumerateArray().Single(c => c.GetProperty("id").GetGuid() == catalog.Id).GetProperty("access").GetString());

        // Administrators list members with their roles; nobody else can.
        using (var viewer = await Api.SendAsync(alice, HttpMethod.Put, $"/api/v1/catalogs/{catalog.Id}/members/victor", new { role = "viewer" }))
        {
            Assert.Equal(HttpStatusCode.OK, viewer.StatusCode);
        }

        var members = await alice.GetFromJsonAsync<JsonElement>(Url($"/api/v1/catalogs/{catalog.Id}/members"), Api.Ct);
        Assert.Equal([("rita", "approver"), ("victor", "viewer")],
            members.EnumerateArray().Select(m => (m.GetProperty("subject").GetString(), m.GetProperty("role").GetString())));
        using (var denied = await rita.GetAsync(Url($"/api/v1/catalogs/{catalog.Id}/members"), Api.Ct))
        {
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        }

        using var missing = await alice.GetAsync(Url($"/api/v1/catalogs/{Guid.NewGuid()}/members"), Api.Ct);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    private async Task<Asset> SeedAsync(Catalog catalog, ReviewStatus status)
    {
        var seeded = await Seed.AssetAsync(fixture, catalog);
        await using var db = fixture.CreateContext();
        var asset = await db.Assets.SingleAsync(a => a.Id == seeded.Id, Api.Ct);
        asset.UpdateMetadata(AssetMetadata.Parse("""{"title":"Lighthouse"}"""), asset.Revision, DateTimeOffset.UtcNow);
        await db.SaveChangesAsync(Api.Ct);
        await db.Database.ExecuteSqlAsync($"UPDATE assets SET review_status = {status.ToString()} WHERE id = {asset.Id}", Api.Ct);
        return await db.Assets.AsNoTracking().SingleAsync(a => a.Id == asset.Id, Api.Ct);
    }

    private static async Task<List<Guid>> IdsAsync(HttpClient client, string url)
    {
        var page = await client.GetFromJsonAsync<JsonElement>(Url(url), Api.Ct);
        return page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid()).Reverse().ToList(); // oldest first
    }

    private static async Task<HttpResponseMessage> DecideAsync(HttpClient client, string assetPath, string decision, int? revision, string? comment = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Url($"{assetPath}/review")) { Content = JsonContent.Create(new { decision, comment }) };
        if (revision is { } value)
        {
            request.Headers.TryAddWithoutValidation("If-Match", $"\"{value}\"");
        }

        request.Headers.Add("X-CSRF-TOKEN", await Api.CsrfAsync(client));
        return await client.SendAsync(request, Api.Ct);
    }

    private static async Task<HttpResponseMessage> ResubmitAsync(HttpClient client, string assetPath, int? revision)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Url($"{assetPath}/review/submit"));
        if (revision is { } value)
        {
            request.Headers.TryAddWithoutValidation("If-Match", $"\"{value}\"");
        }

        request.Headers.Add("X-CSRF-TOKEN", await Api.CsrfAsync(client));
        return await client.SendAsync(request, Api.Ct);
    }

    private static Uri Url(string path) => new(path, UriKind.Relative);
}
