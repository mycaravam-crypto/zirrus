using Microsoft.EntityFrameworkCore;
using Zirrus.Application.Catalogs;
using Zirrus.Domain.Assets;
using Zirrus.Domain.Catalogs;

namespace Zirrus.Infrastructure.Persistence;

/// <summary>EF Core implementation of <see cref="ICatalogReader"/>.</summary>
/// <param name="db">Database context.</param>
internal sealed class CatalogReader(ZirrusDbContext db) : ICatalogReader
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<(Guid Id, string Name, DateTimeOffset CreatedAt, CatalogRole? Role, bool RequiresApproval, bool AllowSelfApproval)>> ListAsync(
        Guid organizationId, string? subject, CancellationToken cancellationToken)
    {
        if (subject is null)
        {
            var all = await db.Catalogs.AsNoTracking()
                .Where(c => c.OrganizationId == organizationId)
                .OrderBy(c => c.Name)
                .Select(c => new { c.Id, c.Name, c.CreatedAt, c.RequiresApproval, c.AllowSelfApproval })
                .ToListAsync(cancellationToken);
            return all.Select(c => (c.Id, c.Name, c.CreatedAt, (CatalogRole?)null, c.RequiresApproval, c.AllowSelfApproval)).ToList();
        }

        // Permission scope is applied in the query itself, before ordering and materialization.
        var granted = await (
                from c in db.Catalogs.AsNoTracking()
                join m in db.CatalogMemberships.AsNoTracking()
                    on new { c.OrganizationId, CatalogId = c.Id } equals new { m.OrganizationId, m.CatalogId }
                where c.OrganizationId == organizationId && m.Subject == subject
                orderby c.Name
                select new { c.Id, c.Name, c.CreatedAt, m.Role, c.RequiresApproval, c.AllowSelfApproval })
            .ToListAsync(cancellationToken);
        return granted.Select(c => (c.Id, c.Name, c.CreatedAt, (CatalogRole?)c.Role, c.RequiresApproval, c.AllowSelfApproval)).ToList();
    }

    /// <inheritdoc />
    public async Task<CatalogRole?> FindRoleAsync(Guid organizationId, Guid catalogId, string subject, CancellationToken cancellationToken) =>
        await db.CatalogMemberships.AsNoTracking()
            .Where(m => m.OrganizationId == organizationId && m.CatalogId == catalogId && m.Subject == subject)
            .Select(m => (CatalogRole?)m.Role)
            .FirstOrDefaultAsync(cancellationToken);

    /// <inheritdoc />
    public Task<bool> ExistsAsync(Guid organizationId, Guid catalogId, CancellationToken cancellationToken) =>
        db.Catalogs.AnyAsync(c => c.OrganizationId == organizationId && c.Id == catalogId, cancellationToken);
}

/// <summary>EF Core implementation of <see cref="ICatalogStore"/>.</summary>
/// <param name="db">Database context.</param>
internal sealed class CatalogStore(ZirrusDbContext db) : ICatalogStore
{
    /// <inheritdoc />
    public Task<Catalog?> FindAsync(Guid organizationId, Guid catalogId, CancellationToken cancellationToken) =>
        db.Catalogs.FirstOrDefaultAsync(c => c.OrganizationId == organizationId && c.Id == catalogId, cancellationToken);

    /// <inheritdoc />
    public Task<bool> NameExistsAsync(Guid organizationId, string name, CancellationToken cancellationToken) =>
        db.Catalogs.AnyAsync(c => c.OrganizationId == organizationId && c.Name == name, cancellationToken);

    /// <inheritdoc />
    public Task<CatalogMembership?> FindMembershipAsync(Catalog catalog, string subject, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        return db.CatalogMemberships.FirstOrDefaultAsync(
            m => m.OrganizationId == catalog.OrganizationId && m.CatalogId == catalog.Id && m.Subject == subject, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<CatalogMembership>> ListMembershipsAsync(Catalog catalog, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        return await db.CatalogMemberships.AsNoTracking()
            .Where(m => m.OrganizationId == catalog.OrganizationId && m.CatalogId == catalog.Id)
            .OrderBy(m => m.Subject)
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    public void Add(Catalog catalog) => db.Catalogs.Add(catalog);

    /// <inheritdoc />
    public void Add(CatalogMembership membership) => db.CatalogMemberships.Add(membership);

    /// <inheritdoc />
    public void Remove(CatalogMembership membership) => db.CatalogMemberships.Remove(membership);

    /// <inheritdoc />
    public Task SaveChangesAsync(CancellationToken cancellationToken) => db.SaveChangesAsync(cancellationToken);

    /// <inheritdoc />
    public async Task<int> SaveApprovalSettingAsync(Catalog catalog, bool requirementChanged, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        // Writes the setting and the staged audit entry first; the catalog row stays locked until commit.
        await db.SaveChangesAsync(cancellationToken);
        var published = 0;
        if (requirementChanged && !catalog.RequiresApproval)
        {
            // Every held asset is published by the system, with a revision bump (open review decisions then
            // fail their If-Match) and one history entry each.
            published = await db.Database.ExecuteSqlAsync($"""
                WITH held AS (
                    SELECT id, organization_id, catalog_id, review_status AS old_status FROM assets
                    WHERE catalog_id = {catalog.Id} AND review_status IN ('Pending', 'ChangesRequested')
                    FOR UPDATE
                ), changed AS (
                    UPDATE assets AS a
                    SET review_status = 'Approved', review_changed_at = {now}, updated_at = {now}, revision = a.revision + 1
                    FROM held WHERE a.id = held.id
                    RETURNING held.id, held.organization_id, held.catalog_id, held.old_status
                )
                INSERT INTO asset_reviews (id, organization_id, catalog_id, asset_id, decision, from_status, to_status, subject, comment, created_at)
                SELECT gen_random_uuid(), organization_id, catalog_id, id, 'ApprovalDisabled', old_status, 'Approved', {AssetReviewRules.SystemSubject}, NULL, {now}
                FROM changed
                """, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return published;
    }
}
