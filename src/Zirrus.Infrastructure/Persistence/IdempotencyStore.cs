using Microsoft.EntityFrameworkCore;
using Zirrus.Application.Idempotency;

namespace Zirrus.Infrastructure.Persistence;

/// <summary>PostgreSQL <c>idempotency_requests</c> table (SQL-managed, IdempotencyKeys migration).</summary>
/// <param name="db">Database context; each statement commits on its own, outside the command's transaction.</param>
internal sealed class IdempotencyStore(ZirrusDbContext db) : IIdempotencyStore
{
    /// <inheritdoc />
    public async Task<IdempotencyRecord?> ClaimAsync(string subject, string key, DateTimeOffset now, DateTimeOffset expiredBefore, CancellationToken cancellationToken)
    {
        // ponytail: expired keys are dropped per caller on their next command; a sweep job if inactive callers' rows ever matter.
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"DELETE FROM idempotency_requests WHERE subject = {subject} AND created_at < {expiredBefore}", cancellationToken);
        var claimed = await db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO idempotency_requests (subject, key, created_at) VALUES ({subject}, {key}, {now}) ON CONFLICT DO NOTHING", cancellationToken);
        if (claimed == 1)
        {
            return null;
        }

        var row = await db.Database.SqlQuery<Row>($"""
            SELECT fingerprint AS "Fingerprint", status_code AS "StatusCode", content_type AS "ContentType",
                   location AS "Location", etag AS "ETag", body AS "Body"
            FROM idempotency_requests WHERE subject = {subject} AND key = {key}
            """).SingleOrDefaultAsync(cancellationToken);

        // A row released between the insert and this read is reported as pending; the caller retries.
        return new IdempotencyRecord
        {
            Fingerprint = row?.Fingerprint,
            Response = row is { StatusCode: { } status, Body: { } body }
                ? new StoredResponse { StatusCode = status, ContentType = row.ContentType, Location = row.Location, ETag = row.ETag, Body = body }
                : null,
        };
    }

    /// <inheritdoc />
    public Task CompleteAsync(string subject, string key, byte[] fingerprint, StoredResponse response, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(response);
        return db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE idempotency_requests
            SET fingerprint = {fingerprint}, status_code = {response.StatusCode}, content_type = {response.ContentType},
                location = {response.Location}, etag = {response.ETag}, body = {response.Body}
            WHERE subject = {subject} AND key = {key}
            """, cancellationToken);
    }

    /// <inheritdoc />
    public Task ReleaseAsync(string subject, string key, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlInterpolatedAsync(
            $"DELETE FROM idempotency_requests WHERE subject = {subject} AND key = {key} AND status_code IS NULL", cancellationToken);

    private sealed class Row
    {
        public byte[]? Fingerprint { get; init; }

        public int? StatusCode { get; init; }

        public string? ContentType { get; init; }

        public string? Location { get; init; }

        public string? ETag { get; init; }

        public byte[]? Body { get; init; }
    }
}
