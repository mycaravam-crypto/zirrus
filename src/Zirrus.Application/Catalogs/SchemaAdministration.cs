using Zirrus.Application.Audit;
using Zirrus.Application.Identity;
using Zirrus.Domain.Assets;
using Zirrus.Domain.Catalogs;

namespace Zirrus.Application.Catalogs;

/// <summary>Catalog schema persistence port.</summary>
public interface ISchemaStore
{
    /// <summary>Finds the catalog within the organization.</summary>
    Task<Catalog?> FindCatalogAsync(Guid organizationId, Guid catalogId, CancellationToken cancellationToken);

    /// <summary>Reads the latest schema, including its fields.</summary>
    Task<MetadataSchema?> FindLatestAsync(Guid organizationId, Guid catalogId, CancellationToken cancellationToken);

    /// <summary>
    /// Inserts a schema and, for a later version, migrates the catalog's asset metadata in the same
    /// transaction; returns false when the version already exists.
    /// </summary>
    Task<bool> TryAddAsync(MetadataSchema schema, SchemaMigration? migration, CancellationToken cancellationToken);
}

/// <summary>Public schema representation.</summary>
/// <param name="Version">Immutable schema version.</param>
/// <param name="Fields">Fields in display order.</param>
public sealed record SchemaDetails(int Version, IReadOnlyList<MetadataFieldDefinition> Fields)
{
    /// <summary>Maps a persisted schema to a read model.</summary>
    public static SchemaDetails From(MetadataSchema schema)
    {
        ArgumentNullException.ThrowIfNull(schema);
        return new(schema.Version, schema.Fields.OrderBy(f => f.Position)
            .Select(f => new MetadataFieldDefinition(f.Key, f.Label, f.Type, f.Required, f.Multiple)).ToList());
    }
}

/// <summary>Catalog-scoped schema reads and administrator-only schema versions (ADR 0012).</summary>
/// <param name="store">Schema persistence.</param>
/// <param name="access">Catalog authorization.</param>
/// <param name="users">Current user.</param>
/// <param name="organization">Organization context.</param>
/// <param name="time">Time source.</param>
/// <param name="audit">Audit log; entries are committed with the change they describe.</param>
public sealed class SchemaAdministration(ISchemaStore store, CatalogAccess access, ICurrentUserAccessor users,
    OrganizationContext organization, TimeProvider time, IAuditLog audit)
{
    /// <summary>Reads the current schema for a visible catalog; version zero denotes no schema.</summary>
    public async Task<OperationResult<SchemaDetails>> GetAsync(Guid catalogId, CancellationToken cancellationToken)
    {
        if (!await access.CanReadAsync(catalogId, cancellationToken))
        {
            return OperationResult.Fail<SchemaDetails>(OperationStatus.NotFound, "Catalog not found.");
        }

        var schema = await store.FindLatestAsync(organization.Id, catalogId, cancellationToken);
        return OperationResult.Ok(schema is null ? new SchemaDetails(0, []) : SchemaDetails.From(schema));
    }

    /// <summary>
    /// Creates the first schema, or the next version when <paramref name="expectedVersion"/> names the
    /// current one; existing asset metadata is migrated with it (ADR 0012).
    /// </summary>
    /// <param name="catalogId">Catalog.</param>
    /// <param name="fields">Field definitions of the new version.</param>
    /// <param name="expectedVersion">Current version from If-Match; required once a schema exists.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    public async Task<OperationResult<SchemaDetails>> CreateAsync(Guid catalogId, IReadOnlyList<MetadataFieldDefinition>? fields,
        int? expectedVersion, CancellationToken cancellationToken)
    {
        if (users.User is not { IsOrganizationAdmin: true })
        {
            return OperationResult.Fail<SchemaDetails>(OperationStatus.Forbidden, "Only organization administrators can manage schemas.");
        }

        var catalog = await store.FindCatalogAsync(organization.Id, catalogId, cancellationToken);
        if (catalog is null)
        {
            return OperationResult.Fail<SchemaDetails>(OperationStatus.NotFound, "Catalog not found.");
        }

        if (fields is null || fields.Any(f => f is null))
        {
            return OperationResult.Fail<SchemaDetails>(OperationStatus.Invalid, "Field definitions are required.");
        }

        var current = await store.FindLatestAsync(organization.Id, catalogId, cancellationToken);
        if (current is not null && expectedVersion is null)
        {
            return OperationResult.Fail<SchemaDetails>(OperationStatus.Conflict, "A schema already exists; send its version in If-Match to create the next one.");
        }

        if ((expectedVersion ?? 0) != (current?.Version ?? 0))
        {
            return OperationResult.Fail<SchemaDetails>(OperationStatus.PreconditionFailed, "The schema version is stale.");
        }

        MetadataSchema schema;
        SchemaMigration? migration = null;
        try
        {
            if (current is null)
            {
                schema = MetadataSchema.Create(catalog, 1, fields, time.GetUtcNow());
            }
            else
            {
                (schema, migration) = MetadataSchema.Evolve(catalog, current, fields, time.GetUtcNow());
            }
        }
        catch (ArgumentException ex)
        {
            return OperationResult.Fail<SchemaDetails>(OperationStatus.Invalid, ex.Message);
        }

        var detail = $"version={schema.Version}; fields={schema.Fields.Count}"
            + (migration is null ? string.Empty : $"; removed={string.Join(',', migration.RemovedKeys)}; wrapped={string.Join(',', migration.WrappedKeys)}");
        audit.Record(new AuditEntry(AuditActions.SchemaCreate, users.User!.Subject, organization.Id, catalogId, schema.Id, detail));
        return await store.TryAddAsync(schema, migration, cancellationToken)
            ? OperationResult.Ok(SchemaDetails.From(schema))
            : OperationResult.Fail<SchemaDetails>(current is null ? OperationStatus.Conflict : OperationStatus.PreconditionFailed,
                current is null ? "A schema already exists." : "The schema version is stale.");
    }
}
