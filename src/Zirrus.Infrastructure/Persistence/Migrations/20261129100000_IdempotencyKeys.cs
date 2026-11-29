using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Zirrus.Infrastructure.Persistence.Migrations;

/// <summary>
/// Idempotency keys for API commands (#45). SQL-managed like the audit tables: the API reads and writes
/// it with raw SQL, and the default privileges give zirrus_app DML on it.
/// </summary>
[DbContext(typeof(ZirrusDbContext))]
[Migration("20261129100000_IdempotencyKeys")]
public sealed class IdempotencyKeys : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE TABLE idempotency_requests (
                subject text NOT NULL,
                key text NOT NULL CHECK (length(key) BETWEEN 1 AND 255),
                created_at timestamptz NOT NULL,
                fingerprint bytea,
                status_code integer,
                content_type text,
                location text,
                etag text,
                body bytea,
                PRIMARY KEY (subject, key),
                CHECK ((status_code IS NULL) = (fingerprint IS NULL))
            );
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("DROP TABLE idempotency_requests;");
}
