using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Zirrus.Domain.Assets;
using Zirrus.Domain.Catalogs;

namespace Zirrus.Api.Tests;

/// <summary>ADR 0012: a new schema version migrates existing metadata, and edits made against the old version fail with 412.</summary>
/// <param name="fixture">Database and API.</param>
public sealed class SchemaEvolutionTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    [Fact]
    public async Task Next_version_migrates_metadata_and_invalidates_stale_edits()
    {
        var catalog = await Seed.CatalogAsync(fixture, ("erin", CatalogRole.Editor));
        using var admin = fixture.Api.ClientAs("alice,admin");
        using var erin = fixture.Api.ClientAs("erin");
        var schemaPath = $"/api/v1/catalogs/{catalog.Id}/metadata-schema";
        MetadataFieldDefinition[] v1 =
        [
            new("title", "Title", MetadataFieldType.Text),
            new("tags", "Tags", MetadataFieldType.Keyword),
            new("legacy", "Legacy", MetadataFieldType.Number),
        ];
        Assert.Equal(HttpStatusCode.Created, (await Api.SendAsync(admin, HttpMethod.Post, schemaPath, v1)).StatusCode);
        var tagged = await AssetWithMetadataAsync(catalog, """{"title":"Harbour","tags":"coast","legacy":3}""");
        var untouched = await AssetWithMetadataAsync(catalog, """{"title":"Dunes"}""");

        using var read = await admin.GetAsync(new Uri(schemaPath, UriKind.Relative), Api.Ct);
        Assert.Equal("\"1\"", read.Headers.ETag!.Tag);

        MetadataFieldDefinition[] v2 =
        [
            new("title", "Headline", MetadataFieldType.Text),
            new("tags", "Tags", MetadataFieldType.Keyword, Multiple: true),
            new("credit", "Credit", MetadataFieldType.Text, Required: true),
        ];
        Assert.Equal(HttpStatusCode.Conflict, (await SchemaAsync(admin, schemaPath, v2, ifMatch: null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SchemaAsync(admin, schemaPath,
            [new("title", "Title", MetadataFieldType.Number)], "\"1\"")).StatusCode);
        using var evolved = await SchemaAsync(admin, schemaPath, v2, "\"1\"");
        Assert.Equal(HttpStatusCode.Created, evolved.StatusCode);
        Assert.Equal("\"2\"", evolved.Headers.ETag!.Tag);
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await SchemaAsync(admin, schemaPath, v2, "\"1\"")).StatusCode);

        await using (var db = fixture.CreateContext())
        {
            var migrated = await db.Assets.AsNoTracking().SingleAsync(a => a.Id == tagged.Id, Api.Ct);
            Assert.Equal("""{"tags":["coast"],"title":"Harbour"}""", Normalize(migrated.Metadata));
            Assert.Equal(tagged.Revision + 1, migrated.Revision);
            Assert.Equal(untouched.Revision + 1, (await db.Assets.AsNoTracking().SingleAsync(a => a.Id == untouched.Id, Api.Ct)).Revision);
        }

        // An editor who loaded the asset under version 1 cannot write a value version 2 removed.
        var stalePath = $"/api/v1/catalogs/{catalog.Id}/assets/{untouched.Id}/metadata";
        using var stale = await MetadataAsync(erin, stalePath, """{"title":"Dunes","legacy":1}""", $"\"{untouched.Revision}\"");
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);

        // Reloaded, the edit is validated against version 2: the removed field is unknown, the new required one is needed.
        var fresh = $"\"{untouched.Revision + 1}\"";
        Assert.Equal(HttpStatusCode.BadRequest, (await MetadataAsync(erin, stalePath, """{"title":"Dunes","legacy":1}""", fresh)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await MetadataAsync(erin, stalePath, """{"title":"Dunes"}""", fresh)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await MetadataAsync(erin, stalePath, """{"title":"Dunes","credit":"Ada"}""", fresh)).StatusCode);
    }

    private async Task<Asset> AssetWithMetadataAsync(Catalog catalog, string json)
    {
        var asset = await Seed.AssetAsync(fixture, catalog);
        await using var db = fixture.CreateContext();
        var tracked = await db.Assets.SingleAsync(a => a.Id == asset.Id, Api.Ct);
        tracked.UpdateMetadata(AssetMetadata.Parse(json), tracked.Revision, DateTimeOffset.UtcNow);
        await db.SaveChangesAsync(Api.Ct);
        return tracked;
    }

    private static string Normalize(string json)
    {
        using var document = JsonDocument.Parse(json);
        return JsonSerializer.Serialize(document.RootElement.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal)
            .ToDictionary(p => p.Name, p => p.Value));
    }

    private static async Task<HttpResponseMessage> SchemaAsync(HttpClient client, string path, MetadataFieldDefinition[] fields, string? ifMatch)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(path, UriKind.Relative)) { Content = JsonContent.Create(fields) };
        request.Headers.Add("X-CSRF-TOKEN", await Api.CsrfAsync(client));
        if (ifMatch is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        }

        return await client.SendAsync(request, Api.Ct);
    }

    private static async Task<HttpResponseMessage> MetadataAsync(HttpClient client, string path, string json, string ifMatch)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, new Uri(path, UriKind.Relative))
        {
            Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("X-CSRF-TOKEN", await Api.CsrfAsync(client));
        request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        return await client.SendAsync(request, Api.Ct);
    }
}
