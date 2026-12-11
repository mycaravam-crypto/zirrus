using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Zirrus.Infrastructure.Persistence.Migrations;

/// <summary>
/// ADR 0013 phase 3: the per-catalog self-approval setting (off, so the four-eyes rule stays the default)
/// and the request-changes and resubmit decisions in the review history.
/// </summary>
[DbContext(typeof(ZirrusDbContext))]
[Migration("20261211180000_ReviewChangesAndSelfApproval")]
public sealed class ReviewChangesAndSelfApproval : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            ALTER TABLE catalogs ADD COLUMN allow_self_approval boolean NOT NULL DEFAULT false;

            ALTER TABLE asset_reviews DROP CONSTRAINT asset_reviews_decision_check;
            ALTER TABLE asset_reviews ADD CONSTRAINT asset_reviews_decision_check
                CHECK (decision IN ('Approve', 'Reject', 'Revoke', 'Reopen', 'ApprovalDisabled', 'RequestChanges', 'Resubmit'));
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("""
            ALTER TABLE asset_reviews DROP CONSTRAINT asset_reviews_decision_check;
            ALTER TABLE asset_reviews ADD CONSTRAINT asset_reviews_decision_check
                CHECK (decision IN ('Approve', 'Reject', 'Revoke', 'Reopen', 'ApprovalDisabled'));
            ALTER TABLE catalogs DROP COLUMN allow_self_approval;
            """);
}
