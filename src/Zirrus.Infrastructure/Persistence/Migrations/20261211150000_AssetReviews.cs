using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Zirrus.Infrastructure.Persistence.Migrations;

/// <summary>
/// Asset approval (ADR 0013 phase 2): the catalog setting, the asset's review status and the review
/// history. Existing assets become <c>NotRequired</c>, so nothing already published is hidden.
/// <c>asset_reviews</c> is SQL-managed like the audit tables; the default privileges give zirrus_app DML.
/// </summary>
[DbContext(typeof(ZirrusDbContext))]
[Migration("20261211150000_AssetReviews")]
public sealed class AssetReviews : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            ALTER TABLE catalogs ADD COLUMN requires_approval boolean NOT NULL DEFAULT false;

            ALTER TABLE assets
                ADD COLUMN review_status character varying(24) NOT NULL DEFAULT 'NotRequired'
                    CONSTRAINT ck_assets_review_status CHECK (review_status IN ('NotRequired', 'Pending', 'Approved', 'ChangesRequested', 'Rejected')),
                ADD COLUMN review_changed_at timestamptz;
            UPDATE assets SET review_changed_at = state_changed_at;
            ALTER TABLE assets ALTER COLUMN review_changed_at SET NOT NULL;

            -- Review queue: pending assets of a catalog, longest waiting first.
            CREATE INDEX ix_assets_review_queue ON assets (catalog_id, review_status, review_changed_at, id);

            CREATE TABLE asset_reviews (
                id uuid PRIMARY KEY,
                organization_id uuid NOT NULL,
                catalog_id uuid NOT NULL,
                asset_id uuid NOT NULL,
                decision character varying(24) NOT NULL
                    CHECK (decision IN ('Approve', 'Reject', 'Revoke', 'Reopen', 'ApprovalDisabled')),
                from_status character varying(24) NOT NULL,
                to_status character varying(24) NOT NULL,
                subject character varying(255) NOT NULL CHECK (length(subject) > 0),
                comment character varying(1000),
                created_at timestamptz NOT NULL,
                FOREIGN KEY (catalog_id, asset_id) REFERENCES assets (catalog_id, id) ON DELETE CASCADE
            );
            CREATE INDEX ix_asset_reviews_asset_id_created_at ON asset_reviews (asset_id, created_at DESC);
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("""
            DROP TABLE asset_reviews;
            DROP INDEX ix_assets_review_queue;
            ALTER TABLE assets DROP COLUMN review_changed_at, DROP COLUMN review_status;
            ALTER TABLE catalogs DROP COLUMN requires_approval;
            """);
}
