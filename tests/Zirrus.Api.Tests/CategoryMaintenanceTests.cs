using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Zirrus.Application.Audit;
using Zirrus.Application.Catalogs;
using Zirrus.Domain.Catalogs;

namespace Zirrus.Api.Tests;

/// <summary>#45: administrators rename, move and delete categories; moves never create a cycle.</summary>
/// <param name="fixture">Database and API.</param>
public sealed class CategoryMaintenanceTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    /// <summary>Renames keep sibling names unique and are reserved for administrators.</summary>
    [Fact]
    public async Task Rename_keeps_sibling_names_unique()
    {
        var catalog = await Seed.CatalogAsync(fixture, ("erin", CatalogRole.Editor));
        using var admin = fixture.Api.ClientAs("alice,admin");
        using var erin = fixture.Api.ClientAs("erin");
        var root = await CreateAsync(admin, catalog.Id, "Events");
        var sibling = await CreateAsync(admin, catalog.Id, "People");
        var path = $"/api/v1/catalogs/{catalog.Id}/categories/{root.Id}/name";

        Assert.Equal(HttpStatusCode.Forbidden, (await Api.SendAsync(erin, HttpMethod.Put, path, new { name = "Festivals" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Api.SendAsync(admin, HttpMethod.Put, path, new { name = sibling.Name })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Api.SendAsync(admin, HttpMethod.Put, path, new { name = "  " })).StatusCode);
        using var renamed = await Api.SendAsync(admin, HttpMethod.Put, path, new { name = " Festivals " });
        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        Assert.Equal("Festivals", (await renamed.Content.ReadFromJsonAsync<CategoryDetails>(Api.Ct))!.Name);

        // A child may share a name with a node elsewhere in the tree, only not with its siblings.
        Assert.NotNull(await CreateAsync(admin, catalog.Id, "People", root.Id));
    }

    /// <summary>A category cannot move under itself or a descendant; legal moves and name clashes behave as documented.</summary>
    [Fact]
    public async Task Moves_refuse_cycles_and_destination_name_clashes()
    {
        var catalog = await Seed.CatalogAsync(fixture);
        using var admin = fixture.Api.ClientAs("alice,admin");
        var a = await CreateAsync(admin, catalog.Id, "A");
        var b = await CreateAsync(admin, catalog.Id, "B", a.Id);
        var c = await CreateAsync(admin, catalog.Id, "C", b.Id);
        await CreateAsync(admin, catalog.Id, "C");

        Assert.Equal(HttpStatusCode.BadRequest, (await MoveAsync(admin, catalog.Id, a.Id, a.Id)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await MoveAsync(admin, catalog.Id, a.Id, b.Id)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await MoveAsync(admin, catalog.Id, a.Id, c.Id)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await MoveAsync(admin, catalog.Id, c.Id, null)).StatusCode); // a root "C" exists
        Assert.Equal(HttpStatusCode.NotFound, (await MoveAsync(admin, catalog.Id, c.Id, Guid.NewGuid())).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await MoveAsync(admin, catalog.Id, c.Id, a.Id)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await MoveAsync(admin, catalog.Id, b.Id, c.Id)).StatusCode); // B now under C

        var tree = await TreeAsync(catalog.Id);
        Assert.Equal(c.Id, tree[b.Id]);
        Assert.Equal(a.Id, tree[c.Id]);
        Assert.Null(tree[a.Id]);
    }

    /// <summary>Opposite moves racing each other never both succeed: the tree stays acyclic.</summary>
    [Fact]
    public async Task Concurrent_opposite_moves_never_create_a_cycle()
    {
        var catalog = await Seed.CatalogAsync(fixture);
        using var admin = fixture.Api.ClientAs("alice,admin");
        for (var round = 0; round < 10; round++)
        {
            var x = await CreateAsync(admin, catalog.Id, $"X{round}");
            var y = await CreateAsync(admin, catalog.Id, $"Y{round}");
            var moves = await Task.WhenAll(MoveAsync(admin, catalog.Id, x.Id, y.Id), MoveAsync(admin, catalog.Id, y.Id, x.Id));
            Assert.Single(moves, m => m.StatusCode == HttpStatusCode.OK);
            Assert.Single(moves, m => m.StatusCode == HttpStatusCode.Conflict);
        }

        var tree = await TreeAsync(catalog.Id);
        foreach (var start in tree.Keys)
        {
            var seen = new HashSet<Guid>();
            for (Guid? node = start; node is { } id; node = tree[id])
            {
                Assert.True(seen.Add(id), "cycle in the category tree");
            }
        }
    }

    /// <summary>Deleting refuses categories with children and removes a leaf's assignments, not its assets; each change is audited once.</summary>
    [Fact]
    public async Task Delete_refuses_parents_and_drops_assignments_only()
    {
        var catalog = await Seed.CatalogAsync(fixture, ("erin", CatalogRole.Editor));
        var asset = await Seed.AssetAsync(fixture, catalog);
        using var admin = fixture.Api.ClientAs("alice,admin");
        using var erin = fixture.Api.ClientAs("erin");
        var parent = await CreateAsync(admin, catalog.Id, "Parent");
        var leaf = await CreateAsync(admin, catalog.Id, "Leaf", parent.Id);
        var assign = $"/api/v1/catalogs/{catalog.Id}/assets/{asset.Id}/categories/{leaf.Id}";
        Assert.Equal(HttpStatusCode.OK, (await Api.SendAsync(erin, HttpMethod.Put, assign)).StatusCode);
        var categories = $"/api/v1/catalogs/{catalog.Id}/categories";

        Assert.Equal(HttpStatusCode.Forbidden, (await Api.SendAsync(erin, HttpMethod.Delete, $"{categories}/{leaf.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Api.SendAsync(admin, HttpMethod.Delete, $"{categories}/{parent.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Api.SendAsync(admin, HttpMethod.Delete, $"{categories}/{leaf.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Api.SendAsync(admin, HttpMethod.Delete, $"{categories}/{leaf.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Api.SendAsync(admin, HttpMethod.Delete, $"{categories}/{parent.Id}")).StatusCode);

        await using var db = fixture.CreateContext();
        Assert.False(await db.AssetCategories.AnyAsync(x => x.AssetId == asset.Id, Api.Ct));
        Assert.True(await db.Assets.AnyAsync(x => x.Id == asset.Id, Api.Ct));
        var deletes = await db.Set<Zirrus.Infrastructure.Audit.AuditEvent>()
            .Where(e => e.CatalogId == catalog.Id && e.Action == AuditActions.CategoryDelete)
            .Select(e => e.ResourceId).ToListAsync(Api.Ct);
        Assert.Equal(new Guid?[] { leaf.Id, parent.Id }.Order(), deletes.Order());
    }

    private static async Task<CategoryDetails> CreateAsync(HttpClient admin, Guid catalogId, string name, Guid? parentId = null)
    {
        using var response = await Api.SendAsync(admin, HttpMethod.Post, $"/api/v1/catalogs/{catalogId}/categories", new { name, parentId });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<CategoryDetails>(Api.Ct))!;
    }

    private static Task<HttpResponseMessage> MoveAsync(HttpClient admin, Guid catalogId, Guid categoryId, Guid? parentId) =>
        Api.SendAsync(admin, HttpMethod.Put, $"/api/v1/catalogs/{catalogId}/categories/{categoryId}/parent", new { parentId });

    private async Task<Dictionary<Guid, Guid?>> TreeAsync(Guid catalogId)
    {
        await using var db = fixture.CreateContext();
        return await db.Categories.Where(c => c.CatalogId == catalogId).ToDictionaryAsync(c => c.Id, c => c.ParentId, Api.Ct);
    }
}
