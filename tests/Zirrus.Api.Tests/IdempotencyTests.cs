using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using SkiaSharp;
using Zirrus.Api.Security;
using Zirrus.Application.Audit;
using Zirrus.Domain.Catalogs;
using Zirrus.Infrastructure.Audit;

namespace Zirrus.Api.Tests;

/// <summary>#45: a repeated command with the same Idempotency-Key returns the original response without a second effect.</summary>
/// <param name="fixture">Database and API.</param>
public sealed class IdempotencyTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    /// <summary>A repeat replays the stored response; a different request under the key gets 422; keys are per caller.</summary>
    [Fact]
    public async Task Json_command_is_replayed_once_and_a_different_request_is_refused()
    {
        var catalog = await Seed.CatalogAsync(fixture);
        using var alice = fixture.Api.ClientAs("alice,admin");
        using var bob = fixture.Api.ClientAs("bob,admin");
        var path = $"/api/v1/catalogs/{catalog.Id}/categories";
        var key = Guid.NewGuid().ToString();

        using var first = await SendAsync(alice, HttpMethod.Post, path, key, new { name = "Events" });
        using var repeat = await SendAsync(alice, HttpMethod.Post, path, key, new { name = "Events" });
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, repeat.StatusCode);
        Assert.Equal(first.Headers.Location, repeat.Headers.Location);
        Assert.Equal(await first.Content.ReadAsStringAsync(Api.Ct), await repeat.Content.ReadAsStringAsync(Api.Ct));
        Assert.False(first.Headers.Contains(Idempotency.ReplayedHeader));
        Assert.True(repeat.Headers.Contains(Idempotency.ReplayedHeader));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await SendAsync(alice, HttpMethod.Post, path, key, new { name = "People" })).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await SendAsync(alice, HttpMethod.Post, $"{path}?x=1", key, new { name = "Events" })).StatusCode);

        // Another caller's identical key is independent: it runs, and conflicts on the existing name.
        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(bob, HttpMethod.Post, path, key, new { name = "Events" })).StatusCode);

        await using var db = fixture.CreateContext();
        Assert.Equal(1, await db.Categories.CountAsync(c => c.CatalogId == catalog.Id, Api.Ct));
        Assert.Equal(1, await db.Set<AuditEvent>().CountAsync(e => e.CatalogId == catalog.Id && e.Action == AuditActions.CategoryCreate, Api.Ct));
    }

    /// <summary>A failed request has no effect, so it is not stored and the key can be used again.</summary>
    [Fact]
    public async Task Failed_request_releases_the_key()
    {
        var catalog = await Seed.CatalogAsync(fixture);
        using var admin = fixture.Api.ClientAs("alice,admin");
        var path = $"/api/v1/catalogs/{catalog.Id}/categories";
        var key = Guid.NewGuid().ToString();
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(admin, HttpMethod.Post, path, key, new { name = " " })).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await SendAsync(admin, HttpMethod.Post, path, key, new { name = "Fixed" })).StatusCode);
    }

    /// <summary>The CSRF check runs before a replay, and malformed keys are rejected.</summary>
    [Fact]
    public async Task Replay_still_requires_the_csrf_token_and_a_valid_key()
    {
        var catalog = await Seed.CatalogAsync(fixture);
        using var admin = fixture.Api.ClientAs("alice,admin");
        var path = $"/api/v1/catalogs/{catalog.Id}/categories";
        var key = Guid.NewGuid().ToString();
        Assert.Equal(HttpStatusCode.Created, (await SendAsync(admin, HttpMethod.Post, path, key, new { name = "Events" })).StatusCode);
        using var noCsrf = await SendAsync(admin, HttpMethod.Post, path, key, new { name = "Events" }, csrf: false);
        Assert.NotEqual(HttpStatusCode.Created, noCsrf.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(admin, HttpMethod.Post, path, "has space", new { name = "Other" })).StatusCode);
    }

    /// <summary>Metadata edits and soft deletion replay their success instead of answering 412 or 404 the second time.</summary>
    [Fact]
    public async Task Metadata_edit_and_soft_delete_replay_their_success()
    {
        var catalog = await Seed.CatalogAsync(fixture, ("erin", CatalogRole.Editor));
        var asset = await Seed.AssetAsync(fixture, catalog);
        using var erin = fixture.Api.ClientAs("erin");
        var path = $"/api/v1/catalogs/{catalog.Id}/assets/{asset.Id}";
        var etag = $"\"{asset.Revision}\"";

        var edit = Guid.NewGuid().ToString();
        using var edited = await SendAsync(erin, HttpMethod.Put, $"{path}/metadata", edit, new { title = "Harbour" }, ifMatch: etag);
        using var editedAgain = await SendAsync(erin, HttpMethod.Put, $"{path}/metadata", edit, new { title = "Harbour" }, ifMatch: etag);
        Assert.Equal(HttpStatusCode.OK, edited.StatusCode);
        Assert.Equal(HttpStatusCode.OK, editedAgain.StatusCode);
        Assert.Equal(edited.Headers.ETag, editedAgain.Headers.ETag);

        var delete = Guid.NewGuid().ToString();
        var current = edited.Headers.ETag!.ToString();
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(erin, HttpMethod.Delete, path, delete, ifMatch: current)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(erin, HttpMethod.Delete, path, delete, ifMatch: current)).StatusCode);

        await using var db = fixture.CreateContext();
        var events = await db.Set<AuditEvent>().Where(e => e.ResourceId == asset.Id).Select(e => e.Action).ToListAsync(Api.Ct);
        Assert.Equal(1, events.Count(a => a == AuditActions.MetadataUpdate));
        Assert.Equal(1, events.Count(a => a == AuditActions.SoftDelete));
    }

    /// <summary>An upload retried with a freshly encoded form (new boundary) is replayed; another file under the key is refused.</summary>
    [Fact]
    public async Task Upload_retry_with_a_new_boundary_creates_one_asset()
    {
        var catalog = await Seed.CatalogAsync(fixture, ("erin", CatalogRole.Editor));
        using var erin = fixture.Api.ClientAs("erin");
        var image = Images.Encode(48, 48, SKEncodedImageFormat.Png);
        var key = Guid.NewGuid().ToString();

        using var first = await UploadAsync(erin, catalog.Id, key, image);
        using var retry = await UploadAsync(erin, catalog.Id, key, image);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, retry.StatusCode);
        Assert.True(retry.Headers.Contains(Idempotency.ReplayedHeader));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await UploadAsync(erin, catalog.Id, key, Images.Encode(40, 40, SKEncodedImageFormat.Png))).StatusCode);

        await using var db = fixture.CreateContext();
        Assert.Equal(1, await db.Assets.CountAsync(a => a.CatalogId == catalog.Id, Api.Ct));
    }

    /// <summary>The fingerprint ignores the boundary however the body is split into reads.</summary>
    [Fact]
    public async Task Fingerprint_ignores_boundaries_across_read_splits()
    {
        var expected = await HashAsync("b1", "--b1\r\nfile-content\r\n--b1--", [int.MaxValue]);
        for (var split = 1; split < 12; split++)
        {
            Assert.Equal(expected, await HashAsync("other-boundary", "--other-boundary\r\nfile-content\r\n--other-boundary--", [split, split + 1, 3]));
        }

        Assert.NotEqual(expected, await HashAsync("b1", "--b1\r\nfile-contenT\r\n--b1--", [int.MaxValue]));
    }

    [Fact]
    public async Task Revoked_or_downgraded_editors_cannot_replay_a_metadata_receipt()
    {
        var catalog = await Seed.CatalogAsync(fixture, ("erin", CatalogRole.Editor));
        var asset = await Seed.AssetAsync(fixture, catalog);
        using var erin = fixture.Api.ClientAs("erin");
        using var admin = fixture.Api.ClientAs("alice,admin");
        var path = $"/api/v1/catalogs/{catalog.Id}/assets/{asset.Id}/metadata";
        var membership = $"/api/v1/catalogs/{catalog.Id}/members/erin";
        var key = Guid.NewGuid().ToString();
        var etag = $"\"{asset.Revision}\"";
        using var first = await SendAsync(erin, HttpMethod.Put, path, key, new { title = "Harbour" }, ifMatch: etag);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        using var downgrade = await SendAsync(admin, HttpMethod.Put, membership, Guid.NewGuid().ToString(), new { role = "viewer" });
        Assert.Equal(HttpStatusCode.OK, downgrade.StatusCode);
        using var denied = await SendAsync(erin, HttpMethod.Put, path, key, new { title = "Harbour" }, ifMatch: etag);
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        Assert.False(denied.Headers.Contains(Idempotency.ReplayedHeader));
        using var revoke = await SendAsync(admin, HttpMethod.Delete, membership, Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.NoContent, revoke.StatusCode);
        using var revoked = await SendAsync(erin, HttpMethod.Put, path, key, new { title = "Harbour" }, ifMatch: etag);
        Assert.Equal(HttpStatusCode.NotFound, revoked.StatusCode);
        Assert.False(revoked.Headers.Contains(Idempotency.ReplayedHeader));
    }

    private static async Task<byte[]> HashAsync(string boundary, string body, int[] chunks)
    {
        var request = new DefaultHttpContext().Request;
        request.Method = "POST";
        request.Path = "/api/v1/x";
        request.ContentType = $"multipart/form-data; boundary={boundary}";
        using var fingerprint = new RequestFingerprint(request);
        var bytes = Encoding.UTF8.GetBytes(body);
        var stream = new FingerprintingStream(new MemoryStream(bytes), fingerprint);
        var buffer = new byte[bytes.Length];
        for (var i = 0; ; i++)
        {
            var size = Math.Min(chunks[i % chunks.Length], buffer.Length);
            if (await stream.ReadAsync(buffer.AsMemory(0, size), Api.Ct) == 0)
            {
                break;
            }
        }

        return await fingerprint.FinishAsync(stream, Api.Ct);
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string path, string key, object? body = null,
        bool csrf = true, string? ifMatch = null)
    {
        using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        request.Headers.Add(Idempotency.Header, key);
        if (csrf)
        {
            request.Headers.Add("X-CSRF-TOKEN", await Api.CsrfAsync(client));
        }

        if (ifMatch is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        }

        return await client.SendAsync(request, Api.Ct);
    }

    private static async Task<HttpResponseMessage> UploadAsync(HttpClient client, Guid catalogId, string key, byte[] image)
    {
        using var file = new ByteArrayContent(image);
        using var form = new MultipartFormDataContent { { file, "file", "harbour.png" } }; // a new random boundary each time
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"/api/v1/catalogs/{catalogId}/assets", UriKind.Relative)) { Content = form };
        request.Headers.Add("X-CSRF-TOKEN", await Api.CsrfAsync(client));
        request.Headers.Add(Idempotency.Header, key);
        return await client.SendAsync(request, Api.Ct);
    }
}
