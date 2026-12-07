using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Zirrus.Infrastructure.Persistence.Migrations;

/// <summary>Allows the audit verifier to read purge sequence evidence without exposing other columns.</summary>
[DbContext(typeof(ZirrusDbContext))]
[Migration("20261207130000_AuditPurgeReadAccess")]
public sealed class AuditPurgeReadAccess : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("GRANT SELECT (seq) ON TABLE public.audit_purged_events TO zirrus_app;");

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("REVOKE SELECT (seq) ON TABLE public.audit_purged_events FROM zirrus_app;");
}
