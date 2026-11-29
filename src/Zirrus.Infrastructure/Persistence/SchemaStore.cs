using Microsoft.EntityFrameworkCore;
using Npgsql;
using Zirrus.Application.Catalogs;
using Zirrus.Domain.Assets;
using Zirrus.Domain.Catalogs;

namespace Zirrus.Infrastructure.Persistence;

/// <summary>PostgreSQL-backed schema persistence.</summary>
/// <param name="db">Database context.</param>
internal sealed class SchemaStore(ZirrusDbContext db) : ISchemaStore
{
    /// <inheritdoc />
    public Task<Catalog?> FindCatalogAsync(Guid organizationId, Guid catalogId, CancellationToken cancellationToken) =>
        db.Catalogs.AsNoTracking().SingleOrDefaultAsync(c => c.OrganizationId == organizationId && c.Id == catalogId, cancellationToken);

    /// <inheritdoc />
    public Task<MetadataSchema?> FindLatestAsync(Guid organizationId, Guid catalogId, CancellationToken cancellationToken) =>
        db.Set<MetadataSchema>().AsNoTracking().Include(s => s.Fields)
            .Where(s => s.OrganizationId == organizationId && s.CatalogId == catalogId)
            .OrderByDescending(s => s.Version).FirstOrDefaultAsync(cancellationToken);

    /// <inheritdoc />
    public async Task<bool> TryAddAsync(MetadataSchema schema, SchemaMigration? migration, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(schema);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        db.Set<MetadataSchema>().Add(schema);
        try
        {
            await db.SaveChangesAsync(cancellationToken); // the version is unique per catalog: a concurrent evolution fails here
            if (migration is not null)
            {
                // Every asset of the catalog gets a new revision, so an edit loaded under the previous version
                // fails with 412 instead of writing values the new version no longer accepts (ADR 0012).
                // ponytail: one UPDATE over the catalog; batch it if catalogs grow far past the #12 workload.
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"UPDATE assets SET metadata = metadata - {migration.RemovedKeys.ToArray()}::text[], revision = revision + 1 WHERE catalog_id = {schema.CatalogId}",
                    cancellationToken);
                foreach (var key in migration.WrappedKeys)
                {
                    await db.Database.ExecuteSqlInterpolatedAsync($"""
                        UPDATE assets SET metadata = jsonb_set(metadata, ARRAY[{key}], jsonb_build_array(metadata -> {key}))
                        WHERE catalog_id = {schema.CatalogId} AND jsonb_typeof(metadata -> {key}) IN ('string', 'number', 'boolean')
                        """, cancellationToken);
                }
            }

            await transaction.CommitAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            db.ChangeTracker.Clear();
            return false;
        }
    }
}
