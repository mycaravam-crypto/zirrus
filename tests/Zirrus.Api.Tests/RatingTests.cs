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
/// ADR 0013 phase 1 on PostgreSQL: per-user ratings, their aggregates, audit, the minRating filter and
/// the rating sort, and that ratings never change the asset's ETag.
/// </summary>
/// <param name="fixture">Database and API.</param>
public sealed class RatingTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    [Fact]
    public async Task Each_reader_has_one_rating_and_the_aggregates_follow()
    {
        var catalog = await Seed.CatalogAsync(fixture, ("erin", CatalogRole.Editor), ("victor", CatalogRole.Viewer));
        var asset = await Seed.AssetAsync(fixture, catalog);
        var path = $"/api/v1/catalogs/{catalog.Id}/assets/{asset.Id}";
        using var erin = fixture.Api.ClientAs("erin");
        using var victor = fixture.Api.ClientAs("victor");
        var etag = (await erin.GetAsync(Url(path), Api.Ct)).Headers.ETag;

        Assert.Equal((1, 5m, 5), await RateAsync(victor, path, 5));
        Assert.Equal((2, 3.5m, 2), await RateAsync(erin, path, 2));
        Assert.Equal((2, 2.5m, 3), await RateAsync(victor, path, 3)); // replaces victor's 5

        var details = await victor.GetFromJsonAsync<JsonElement>(Url(path), Api.Ct);
        Assert.Equal((2, 2.5m, 3), Summary(details.GetProperty("rating")));
        var list = await victor.GetFromJsonAsync<JsonElement>(Url($"/api/v1/catalogs/{catalog.Id}/assets"), Api.Ct);
        var listed = Assert.Single(list.GetProperty("items").EnumerateArray()).GetProperty("rating");
        Assert.Equal((2, 2.5m, (int?)null), Summary(listed));

        // Ratings are not edits: the ETag is unchanged, so an editor's open metadata edit still applies.
        using (var current = await erin.GetAsync(Url(path), Api.Ct))
        {
            Assert.Equal(etag, current.Headers.ETag);
        }

        using (var cleared = await Api.SendAsync(victor, HttpMethod.Delete, $"{path}/rating"))
        {
            Assert.Equal(HttpStatusCode.OK, cleared.StatusCode);
            Assert.Equal((1, 2m, (int?)null), Summary(await cleared.Content.ReadFromJsonAsync<JsonElement>(Api.Ct)));
        }

        using (var again = await Api.SendAsync(victor, HttpMethod.Delete, $"{path}/rating"))
        {
            Assert.Equal(HttpStatusCode.OK, again.StatusCode); // idempotent
        }

        await using var db = fixture.CreateContext();
        var stored = await db.Assets.AsNoTracking().SingleAsync(a => a.Id == asset.Id, Api.Ct);
        Assert.Equal((1, 2, 2.000m), (stored.RatingCount, stored.RatingSum, stored.RatingAverage));

        // One event per effective change; the repeated delete and an unchanged re-rating record nothing.
        Assert.Equal((1, 2m, 2), await RateAsync(erin, path, 2));
        var events = await db.Set<AuditEvent>().AsNoTracking()
            .Where(e => e.ResourceId == asset.Id && e.Action.StartsWith("asset.rating"))
            .OrderBy(e => e.Seq).Select(e => new { e.Action, e.Actor, e.Detail }).ToListAsync(Api.Ct);
        Assert.Equal(
            [(AuditActions.RatingSet, "victor", "stars=5"), (AuditActions.RatingSet, "erin", "stars=2"), (AuditActions.RatingSet, "victor", "stars=3"), (AuditActions.RatingDelete, "victor", (string?)null)],
            events.Select(e => (e.Action, e.Actor, e.Detail)));
    }

    [Fact]
    public async Task Only_readers_of_active_assets_can_rate_and_stars_are_bounded()
    {
        var catalog = await Seed.CatalogAsync(fixture, ("erin", CatalogRole.Editor), ("victor", CatalogRole.Viewer));
        var active = await Seed.AssetAsync(fixture, catalog);
        var pending = await Seed.AssetAsync(fixture, catalog, AssetState.Quarantined);
        var path = $"/api/v1/catalogs/{catalog.Id}/assets";
        using var erin = fixture.Api.ClientAs("erin");
        using var oscar = fixture.Api.ClientAs("oscar");

        foreach (var stars in new[] { 0, 6 })
        {
            using var invalid = await Api.SendAsync(erin, HttpMethod.Put, $"{path}/{active.Id}/rating", new { stars });
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        }

        using var notActive = await Api.SendAsync(erin, HttpMethod.Put, $"{path}/{pending.Id}/rating", new { stars = 3 });
        Assert.Equal(HttpStatusCode.NotFound, notActive.StatusCode);
        using var outsider = await Api.SendAsync(oscar, HttpMethod.Put, $"{path}/{active.Id}/rating", new { stars = 3 });
        Assert.Equal(HttpStatusCode.NotFound, outsider.StatusCode);
        using var noCsrf = await Api.SendAsync(erin, HttpMethod.Put, $"{path}/{active.Id}/rating", new { stars = 3 }, csrf: false);
        Assert.NotEqual(HttpStatusCode.OK, noCsrf.StatusCode);

        await using var db = fixture.CreateContext();
        Assert.Equal(0, await db.Assets.Where(a => a.CatalogId == catalog.Id).SumAsync(a => a.RatingCount, Api.Ct));
    }

    [Fact]
    public async Task Concurrent_ratings_keep_the_aggregates_exact()
    {
        var users = Enumerable.Range(0, 12).Select(i => $"rater{i}").ToArray();
        var catalog = await Seed.CatalogAsync(fixture, users.Select(u => (u, CatalogRole.Viewer)).ToArray());
        var asset = await Seed.AssetAsync(fixture, catalog);
        var path = $"/api/v1/catalogs/{catalog.Id}/assets/{asset.Id}";

        await Task.WhenAll(users.Select(async (user, i) =>
        {
            using var client = fixture.Api.ClientAs(user);
            await RateAsync(client, path, (i % 5) + 1);
        }));

        await using var db = fixture.CreateContext();
        var stored = await db.Assets.AsNoTracking().SingleAsync(a => a.Id == asset.Id, Api.Ct);
        var expectedSum = users.Select((_, i) => (i % 5) + 1).Sum();
        Assert.Equal((12, expectedSum), (stored.RatingCount, stored.RatingSum));
    }

    [Fact]
    public async Task Min_rating_and_rating_sort_page_through_every_asset_once()
    {
        var users = new[] { "u1", "u2", "u3" };
        var catalog = await Seed.CatalogAsync(fixture, [.. users.Select(u => (u, CatalogRole.Viewer)), ("victor", CatalogRole.Viewer)]);
        var path = $"/api/v1/catalogs/{catalog.Id}/assets";
        int[][] ratings = [[5, 5], [4, 5], [4, 5], [3], [], [1, 2, 2], [5]];
        var assets = new List<(Guid Id, decimal Average)>();
        foreach (var stars in ratings)
        {
            var asset = await Seed.AssetAsync(fixture, catalog);
            for (var i = 0; i < stars.Length; i++)
            {
                using var client = fixture.Api.ClientAs(users[i]);
                await RateAsync(client, $"{path}/{asset.Id}", stars[i]);
            }

            assets.Add((asset.Id, stars.Length == 0 ? 0 : Math.Round((decimal)stars.Sum() / stars.Length, 3)));
        }

        using var victor = fixture.Api.ClientAs("victor");

        // Highest average first, ties newest first, unrated last; pages of two never repeat or skip.
        var expected = assets.Select((a, i) => (a.Id, a.Average, i)).OrderByDescending(a => a.Average).ThenByDescending(a => a.i).Select(a => a.Id).ToList();
        var seen = new List<Guid>();
        string? cursor = null;
        do
        {
            var url = $"{path}?sort=rating&limit=2" + (cursor is null ? string.Empty : $"&cursor={cursor}");
            var page = await victor.GetFromJsonAsync<JsonElement>(Url(url), Api.Ct);
            seen.AddRange(page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid()));
            cursor = page.GetProperty("nextCursor").GetString();
        }
        while (cursor is not null);
        Assert.Equal(expected, seen);

        // minRating=4 keeps averages >= 4 only, in results and counts.
        var filtered = await victor.GetFromJsonAsync<JsonElement>(Url($"{path}?minRating=4"), Api.Ct);
        var expectedFiltered = assets.Where(a => a.Average >= 4).Select(a => a.Id).ToHashSet();
        Assert.Equal(expectedFiltered, filtered.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid()).ToHashSet());
        var facets = await victor.GetFromJsonAsync<JsonElement>(Url($"{path}/facets?minRating=4"), Api.Ct);
        Assert.Equal(expectedFiltered.Count, facets.GetProperty("total").GetInt32());

        // A cursor from one order is refused by the other; unknown sorts and out-of-range filters are 400.
        var newestPage = await victor.GetFromJsonAsync<JsonElement>(Url($"{path}?limit=1"), Api.Ct);
        foreach (var bad in new[] { $"{path}?sort=rating&cursor={newestPage.GetProperty("nextCursor").GetString()}", $"{path}?sort=oldest", $"{path}?minRating=0", $"{path}/facets?minRating=6" })
        {
            using var response = await victor.GetAsync(Url(bad), Api.Ct);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
    }

    private static async Task<(int Count, decimal? Average, int? Mine)> RateAsync(HttpClient client, string assetPath, int stars)
    {
        using var response = await Api.SendAsync(client, HttpMethod.Put, $"{assetPath}/rating", new { stars });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return Summary(await response.Content.ReadFromJsonAsync<JsonElement>(Api.Ct));
    }

    private static (int Count, decimal? Average, int? Mine) Summary(JsonElement rating) => (
        rating.GetProperty("count").GetInt32(),
        rating.GetProperty("average").ValueKind == JsonValueKind.Null ? null : rating.GetProperty("average").GetDecimal(),
        rating.GetProperty("mine").ValueKind == JsonValueKind.Null ? null : rating.GetProperty("mine").GetInt32());

    private static Uri Url(string path) => new(path, UriKind.Relative);
}
