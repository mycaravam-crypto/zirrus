namespace Zirrus.Application.Idempotency;

/// <summary>A stored successful response, replayed for a repeated Idempotency-Key.</summary>
public sealed class StoredResponse
{
    /// <summary>HTTP status code (2xx).</summary>
    public int StatusCode { get; init; }

    /// <summary>Content-Type header, if any.</summary>
    public string? ContentType { get; init; }

    /// <summary>Location header, if any.</summary>
    public string? Location { get; init; }

    /// <summary>ETag header, if any.</summary>
    public string? ETag { get; init; }

    /// <summary>Response body.</summary>
    public byte[] Body { get; init; } = [];
}

/// <summary>An existing key: pending while <see cref="Response"/> is null.</summary>
public sealed class IdempotencyRecord
{
    /// <summary>SHA-256 fingerprint of the original request; null while pending.</summary>
    public byte[]? Fingerprint { get; init; }

    /// <summary>The stored response; null while the original request is still running.</summary>
    public StoredResponse? Response { get; init; }
}

/// <summary>
/// Idempotency keys per caller (ingestion-api-ui.md, REST conventions). A key is claimed before the
/// command runs; a successful response is stored with the request fingerprint, a failed one releases it.
/// </summary>
public interface IIdempotencyStore
{
    /// <summary>
    /// Claims a key for the caller, first dropping the caller's keys created before <paramref name="expiredBefore"/>.
    /// </summary>
    /// <returns>Null when the key was claimed; otherwise the existing record.</returns>
    Task<IdempotencyRecord?> ClaimAsync(string subject, string key, DateTimeOffset now, DateTimeOffset expiredBefore, CancellationToken cancellationToken);

    /// <summary>Stores the successful response of a claimed key.</summary>
    Task CompleteAsync(string subject, string key, byte[] fingerprint, StoredResponse response, CancellationToken cancellationToken);

    /// <summary>Releases a claimed key after a failed request, so it may be retried.</summary>
    Task ReleaseAsync(string subject, string key, CancellationToken cancellationToken);
}
