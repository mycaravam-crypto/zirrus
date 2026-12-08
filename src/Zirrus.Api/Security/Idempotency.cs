using System.Security.Cryptography;
using System.Text;
using Microsoft.Net.Http.Headers;
using Zirrus.Application.Identity;
using Zirrus.Application.Catalogs;
using Zirrus.Application.Idempotency;

namespace Zirrus.Api.Security;

/// <summary>
/// <c>Idempotency-Key</c> on unsafe API methods (ingestion-api-ui.md, REST conventions). The first request
/// with a key runs; a successful response is stored for 24 hours and replayed for a repeat of the same
/// request, a different request under the key gets 422, and a repeat while the first still runs gets 409.
/// Failed requests change nothing, so they are not stored and the key may be retried.
/// </summary>
internal static class Idempotency
{
    /// <summary>Request header.</summary>
    public const string Header = "Idempotency-Key";

    /// <summary>Response header marking a replayed response.</summary>
    public const string ReplayedHeader = "Idempotent-Replayed";

    /// <summary>How long a key is remembered.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromHours(24);

    /// <summary>
    /// Middleware: buffers non-multipart bodies of keyed requests, so the filter can fingerprint a JSON body
    /// after model binding has read it. Multipart uploads are fingerprinted while they stream instead.
    /// </summary>
    public static Task BufferKeyedBodies(HttpContext http, RequestDelegate next)
    {
        if (http.Request.Headers.ContainsKey(Header) && !IsMultipart(http.Request))
        {
            http.Request.EnableBuffering();
        }

        return next(http);
    }

    /// <summary>Endpoint filter; runs after the CSRF check, so a replay never bypasses it.</summary>
    public static async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var values = http.Request.Headers[Header];
        if (values.Count == 0 || HttpMethods.IsGet(http.Request.Method) || HttpMethods.IsHead(http.Request.Method))
        {
            return await next(context);
        }

        var key = values.ToString();
        if (values.Count > 1 || key.Length is 0 or > 255 || key.Any(c => c is < '!' or > '~'))
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Idempotency-Key must be 1–255 visible ASCII characters.");
        }

        var services = http.RequestServices;
        if (services.GetRequiredService<ICurrentUserAccessor>().User?.Subject is not { } subject)
        {
            return await next(context); // not reached: every /api route requires a signed-in user
        }

        var store = services.GetRequiredService<IIdempotencyStore>();
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
        using var fingerprint = new RequestFingerprint(http.Request);
        if (!http.Request.Body.CanSeek)
        {
            http.Request.Body = new FingerprintingStream(http.Request.Body, fingerprint);
        }

        var existing = await store.ClaimAsync(subject, key, now, now - Window, http.RequestAborted);
        if (existing is not null)
        {
            // A receipt is not an authorization grant. All current catalog-scoped commands require edit access.
            if (http.Request.RouteValues.TryGetValue("catalogId", out var routeCatalog)
                && Guid.TryParse(routeCatalog?.ToString(), out var catalogId))
            {
                var access = services.GetRequiredService<CatalogAccess>();
                if (!await access.CanEditAsync(catalogId, http.RequestAborted))
                {
                    return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Catalog not found.");
                }
            }

            return await ReplayAsync(http, existing, fingerprint);
        }

        var original = http.Response.Body;
        using var buffer = new MemoryStream();
        try
        {
            var result = await next(context);
            http.Response.Body = buffer;
            try
            {
                if (result is IResult executable)
                {
                    await executable.ExecuteAsync(http);
                }
                else if (result is not null)
                {
                    await http.Response.WriteAsJsonAsync(result, http.RequestAborted);
                }
            }
            finally
            {
                http.Response.Body = original;
            }

            var status = http.Response.StatusCode;
            if (status is >= 200 and < 300)
            {
                var headers = http.Response.Headers;
                await store.CompleteAsync(subject, key, await fingerprint.FinishAsync(http.Request.Body, http.RequestAborted), new StoredResponse
                {
                    StatusCode = status,
                    ContentType = http.Response.ContentType,
                    Location = headers.Location.Count > 0 ? headers.Location.ToString() : null,
                    ETag = headers.ETag.Count > 0 ? headers.ETag.ToString() : null,
                    Body = buffer.ToArray(),
                }, CancellationToken.None);
            }
            else
            {
                await store.ReleaseAsync(subject, key, CancellationToken.None);
            }
        }
        catch
        {
            await store.ReleaseAsync(subject, key, CancellationToken.None);
            throw;
        }

        buffer.Position = 0;
        await buffer.CopyToAsync(original, http.RequestAborted);
        return Results.Empty;
    }

    private static async Task<IResult> ReplayAsync(HttpContext http, IdempotencyRecord existing, RequestFingerprint fingerprint)
    {
        if (existing.Response is not { } stored)
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "A request with this Idempotency-Key is still being processed.");
        }

        var hash = await fingerprint.FinishAsync(http.Request.Body, http.RequestAborted);
        if (existing.Fingerprint is null || !CryptographicOperations.FixedTimeEquals(hash, existing.Fingerprint))
        {
            return Results.Problem(statusCode: StatusCodes.Status422UnprocessableEntity, title: "This Idempotency-Key was already used for a different request.");
        }

        http.Response.StatusCode = stored.StatusCode;
        http.Response.ContentType = stored.ContentType;
        if (stored.Location is not null)
        {
            http.Response.Headers.Location = stored.Location;
        }

        if (stored.ETag is not null)
        {
            http.Response.Headers.ETag = stored.ETag;
        }

        http.Response.Headers[ReplayedHeader] = "true";
        await http.Response.Body.WriteAsync(stored.Body, http.RequestAborted);
        return Results.Empty;
    }

    private static bool IsMultipart(HttpRequest request) =>
        request.ContentType?.StartsWith("multipart/", StringComparison.OrdinalIgnoreCase) == true;
}

/// <summary>
/// SHA-256 over the method, path and query, If-Match, media type and body. Multipart boundaries are left
/// out, so a client that re-encodes the same form for a retry sends the same fingerprint.
/// </summary>
internal sealed class RequestFingerprint : IDisposable
{
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private readonly byte[]? _boundary;
    private byte[] _carry = [];

    public RequestFingerprint(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var mediaType = MediaTypeHeaderValue.TryParse(request.ContentType, out var parsed) ? parsed : null;
        var boundary = HeaderUtilities.RemoveQuotes(mediaType?.Boundary ?? default).Value;
        _boundary = string.IsNullOrEmpty(boundary) ? null : Encoding.UTF8.GetBytes(boundary);
        _hash.AppendData(Encoding.UTF8.GetBytes(
            $"{request.Method}\n{request.Path}{request.QueryString}\n{request.Headers.IfMatch}\n{mediaType?.MediaType.Value}\n"));
    }

    /// <summary>Adds body bytes, removing boundary occurrences even when one spans two calls.</summary>
    public void Append(ReadOnlySpan<byte> data)
    {
        if (_boundary is null)
        {
            _hash.AppendData(data);
            return;
        }

        ReadOnlySpan<byte> rest = [.. _carry, .. data];
        for (var at = rest.IndexOf(_boundary); at >= 0; at = rest.IndexOf(_boundary))
        {
            _hash.AppendData(rest[..at]);
            rest = rest[(at + _boundary.Length)..];
        }

        var keep = Math.Min(_boundary.Length - 1, rest.Length);
        _hash.AppendData(rest[..^keep]);
        _carry = rest[^keep..].ToArray();
    }

    /// <summary>Hashes the rest of the body (all of it when buffered) and returns the fingerprint.</summary>
    public async Task<byte[]> FinishAsync(Stream body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        var buffered = body.CanSeek;
        if (buffered)
        {
            body.Position = 0;
        }

        var chunk = new byte[81920];
        int read;
        while ((read = await body.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffered)
            {
                Append(chunk.AsSpan(0, read)); // a FingerprintingStream appends by itself
            }
        }

        _hash.AppendData(_carry);
        _carry = [];
        return _hash.GetHashAndReset();
    }

    public void Dispose() => _hash.Dispose();
}

/// <summary>Read-only pass-through that feeds every byte read into a <see cref="RequestFingerprint"/>.</summary>
/// <param name="inner">Request body.</param>
/// <param name="fingerprint">Fingerprint to feed.</param>
internal sealed class FingerprintingStream(Stream inner, RequestFingerprint fingerprint) : Stream
{
    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var read = await inner.ReadAsync(buffer, cancellationToken);
        fingerprint.Append(buffer.Span[..read]);
        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count)
    {
        var read = inner.Read(buffer, offset, count);
        fingerprint.Append(buffer.AsSpan(offset, read));
        return read;
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
