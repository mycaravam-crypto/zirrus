using Zirrus.Application.Audit;
using Zirrus.Application.Identity;
using Zirrus.Domain.Catalogs;

namespace Zirrus.Application.Catalogs;

/// <summary>Port for changing catalogs and memberships; implemented by the infrastructure layer.</summary>
public interface ICatalogStore
{
    /// <summary>Loads a catalog scoped to the organization; another organization's catalog resolves to null.</summary>
    /// <param name="organizationId">Organization.</param>
    /// <param name="catalogId">Catalog.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    /// <returns>The catalog, or null.</returns>
    Task<Catalog?> FindAsync(Guid organizationId, Guid catalogId, CancellationToken cancellationToken);

    /// <summary>Checks whether a catalog name is taken in the organization.</summary>
    /// <param name="organizationId">Organization.</param>
    /// <param name="name">Trimmed name.</param>
    /// <param name="cancellationToken">Cancels the check.</param>
    /// <returns>True when taken.</returns>
    Task<bool> NameExistsAsync(Guid organizationId, string name, CancellationToken cancellationToken);

    /// <summary>Finds a membership.</summary>
    /// <param name="catalog">Catalog.</param>
    /// <param name="subject">Subject.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    /// <returns>The membership, or null.</returns>
    Task<CatalogMembership?> FindMembershipAsync(Catalog catalog, string subject, CancellationToken cancellationToken);

    /// <summary>Lists a catalog's memberships, ordered by subject.</summary>
    /// <param name="catalog">Catalog.</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    /// <returns>The memberships.</returns>
    Task<IReadOnlyList<CatalogMembership>> ListMembershipsAsync(Catalog catalog, CancellationToken cancellationToken);

    /// <summary>Stages a new catalog.</summary>
    /// <param name="catalog">Catalog.</param>
    void Add(Catalog catalog);

    /// <summary>Stages a new membership.</summary>
    /// <param name="membership">Membership.</param>
    void Add(CatalogMembership membership);

    /// <summary>Stages removal of a membership.</summary>
    /// <param name="membership">Membership.</param>
    void Remove(CatalogMembership membership);

    /// <summary>Commits staged changes in one transaction.</summary>
    /// <param name="cancellationToken">Cancels the save.</param>
    Task SaveChangesAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Commits changed approval settings with the staged audit entries. When the approval requirement was
    /// just turned off, every held (pending or changes-requested) asset is approved by the system in the
    /// same transaction, with a history entry each (ADR 0013).
    /// </summary>
    /// <param name="catalog">Tracked catalog with its new settings.</param>
    /// <param name="requirementChanged">The approval requirement changed in this request.</param>
    /// <param name="now">Current time.</param>
    /// <param name="cancellationToken">Cancels the save.</param>
    /// <returns>Number of assets published by the change.</returns>
    Task<int> SaveApprovalSettingAsync(Catalog catalog, bool requirementChanged, DateTimeOffset now, CancellationToken cancellationToken);
}

/// <summary>A catalog's approval settings after a change.</summary>
/// <param name="RequiresApproval">New assets wait for an approver.</param>
/// <param name="AllowSelfApproval">Uploaders may approve their own assets.</param>
/// <param name="PublishedAssets">Held assets published because approval was turned off.</param>
public sealed record CatalogApprovalSettings(bool RequiresApproval, bool AllowSelfApproval, int PublishedAssets);

/// <summary>A catalog member as returned to administrators.</summary>
/// <param name="Subject">Identity-provider subject.</param>
/// <param name="Role">Role name: <c>approver</c>, <c>editor</c> or <c>viewer</c>.</param>
/// <param name="GrantedAt">When the role was granted (UTC).</param>
public sealed record CatalogMember(string Subject, string Role, DateTimeOffset GrantedAt);

/// <summary>Organization-administrator use cases: create catalogs and manage role assignments.</summary>
/// <param name="store">Catalog write port.</param>
/// <param name="users">Current user accessor.</param>
/// <param name="organization">Organization context.</param>
/// <param name="time">Time source.</param>
/// <param name="audit">Audit log; entries are committed with the change they describe.</param>
public sealed class CatalogAdministration(ICatalogStore store, ICurrentUserAccessor users, OrganizationContext organization, TimeProvider time, IAuditLog audit)
{
    /// <summary>Creates a catalog. Organization administrators only.</summary>
    /// <param name="name">Catalog name.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The created catalog, or Forbidden, Invalid or Conflict.</returns>
    public async Task<OperationResult<CatalogSummary>> CreateCatalogAsync(string name, CancellationToken cancellationToken)
    {
        if (users.User is not { IsOrganizationAdmin: true })
        {
            return OperationResult.Fail<CatalogSummary>(OperationStatus.Forbidden, "Only organization administrators can create catalogs.");
        }

        Catalog catalog;
        try
        {
            catalog = Catalog.Create(organization.Id, name, time.GetUtcNow());
        }
        catch (ArgumentException ex)
        {
            return OperationResult.Fail<CatalogSummary>(OperationStatus.Invalid, ex.Message);
        }

        if (await store.NameExistsAsync(organization.Id, catalog.Name, cancellationToken))
        {
            return OperationResult.Fail<CatalogSummary>(OperationStatus.Conflict, "A catalog with this name already exists.");
        }

        store.Add(catalog);
        audit.Record(new AuditEntry(AuditActions.CatalogCreate, users.User.Subject, organization.Id, catalog.Id, catalog.Id));
        await store.SaveChangesAsync(cancellationToken);
        return OperationResult.Ok<CatalogSummary>(new CatalogSummary(catalog.Id, catalog.Name, catalog.CreatedAt, "admin"));
    }

    /// <summary>Lists the members of a catalog and their roles. Organization administrators only.</summary>
    /// <param name="catalogId">Catalog.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The members ordered by subject, or Forbidden or NotFound.</returns>
    public async Task<OperationResult<IReadOnlyList<CatalogMember>>> ListMembersAsync(Guid catalogId, CancellationToken cancellationToken)
    {
        if (users.User is not { IsOrganizationAdmin: true })
        {
            return OperationResult.Fail<IReadOnlyList<CatalogMember>>(OperationStatus.Forbidden, "Only organization administrators can manage roles.");
        }

        var catalog = await store.FindAsync(organization.Id, catalogId, cancellationToken);
        if (catalog is null)
        {
            return OperationResult.Fail<IReadOnlyList<CatalogMember>>(OperationStatus.NotFound, "Catalog not found.");
        }

        var memberships = await store.ListMembershipsAsync(catalog, cancellationToken);
        return OperationResult.Ok<IReadOnlyList<CatalogMember>>(memberships.Select(ToMember).ToList());
    }

    /// <summary>Grants or changes a user's role in a catalog. Organization administrators only.</summary>
    /// <param name="catalogId">Catalog.</param>
    /// <param name="subject">Identity-provider subject of the user.</param>
    /// <param name="role">Role to grant.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The membership, or Forbidden, NotFound or Invalid.</returns>
    public async Task<OperationResult<CatalogMember>> SetMemberAsync(Guid catalogId, string subject, CatalogRole role, CancellationToken cancellationToken)
    {
        if (users.User is not { IsOrganizationAdmin: true })
        {
            return OperationResult.Fail<CatalogMember>(OperationStatus.Forbidden, "Only organization administrators can manage roles.");
        }

        var catalog = await store.FindAsync(organization.Id, catalogId, cancellationToken);
        if (catalog is null)
        {
            return OperationResult.Fail<CatalogMember>(OperationStatus.NotFound, "Catalog not found.");
        }

        var now = time.GetUtcNow();
        var membership = await store.FindMembershipAsync(catalog, subject, cancellationToken);
        try
        {
            if (membership is null)
            {
                membership = CatalogMembership.Grant(catalog, subject, role, now);
                store.Add(membership);
            }
            else
            {
                membership.ChangeRole(role, now);
            }
        }
        catch (ArgumentException ex)
        {
            return OperationResult.Fail<CatalogMember>(OperationStatus.Invalid, ex.Message);
        }

        audit.Record(new AuditEntry(AuditActions.MemberGrant, users.User.Subject, organization.Id, catalog.Id, Detail: $"subject={subject}; role={ToMember(membership).Role}"));
        await store.SaveChangesAsync(cancellationToken);
        return OperationResult.Ok<CatalogMember>(ToMember(membership));
    }

    /// <summary>Removes a user's role in a catalog. Organization administrators only.</summary>
    /// <param name="catalogId">Catalog.</param>
    /// <param name="subject">Identity-provider subject of the user.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Ok when removed, or Forbidden or NotFound.</returns>
    public async Task<OperationResult<bool>> RemoveMemberAsync(Guid catalogId, string subject, CancellationToken cancellationToken)
    {
        if (users.User is not { IsOrganizationAdmin: true })
        {
            return OperationResult.Fail<bool>(OperationStatus.Forbidden, "Only organization administrators can manage roles.");
        }

        var catalog = await store.FindAsync(organization.Id, catalogId, cancellationToken);
        var membership = catalog is null ? null : await store.FindMembershipAsync(catalog, subject, cancellationToken);
        if (membership is null)
        {
            return OperationResult.Fail<bool>(OperationStatus.NotFound, "Membership not found.");
        }

        store.Remove(membership);
        audit.Record(new AuditEntry(AuditActions.MemberRevoke, users.User.Subject, organization.Id, catalogId, Detail: $"subject={subject}"));
        await store.SaveChangesAsync(cancellationToken);
        return OperationResult.Ok<bool>(true);
    }

    /// <summary>
    /// Changes a catalog's approval settings (ADR 0013). Organization administrators only. Turning approval
    /// on leaves existing assets published; turning it off publishes every held asset. Self-approval lets
    /// uploaders approve their own assets.
    /// </summary>
    /// <param name="catalogId">Catalog.</param>
    /// <param name="requiresApproval">New approval requirement, or null to keep it.</param>
    /// <param name="allowSelfApproval">New self-approval setting, or null to keep it.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The settings, or Forbidden or NotFound.</returns>
    public async Task<OperationResult<CatalogApprovalSettings>> SetApprovalAsync(Guid catalogId, bool? requiresApproval, bool? allowSelfApproval, CancellationToken cancellationToken)
    {
        if (users.User is not { IsOrganizationAdmin: true })
        {
            return OperationResult.Fail<CatalogApprovalSettings>(OperationStatus.Forbidden, "Only organization administrators can change approval settings.");
        }

        var catalog = await store.FindAsync(organization.Id, catalogId, cancellationToken);
        if (catalog is null)
        {
            return OperationResult.Fail<CatalogApprovalSettings>(OperationStatus.NotFound, "Catalog not found.");
        }

        var requirementChanged = requiresApproval is { } required && catalog.SetRequiresApproval(required);
        var selfApprovalChanged = allowSelfApproval is { } allowed && catalog.SetAllowSelfApproval(allowed);
        if (!requirementChanged && !selfApprovalChanged)
        {
            return OperationResult.Ok(new CatalogApprovalSettings(catalog.RequiresApproval, catalog.AllowSelfApproval, 0));
        }

        if (requirementChanged)
        {
            audit.Record(new AuditEntry(AuditActions.CatalogApprovalUpdate, users.User.Subject, organization.Id, catalog.Id,
                Detail: $"requires_approval={(catalog.RequiresApproval ? "true" : "false")}"));
        }

        if (selfApprovalChanged)
        {
            audit.Record(new AuditEntry(AuditActions.CatalogSelfApprovalUpdate, users.User.Subject, organization.Id, catalog.Id,
                Detail: $"allow_self_approval={(catalog.AllowSelfApproval ? "true" : "false")}"));
        }

        var published = await store.SaveApprovalSettingAsync(catalog, requirementChanged, time.GetUtcNow(), cancellationToken);
        return OperationResult.Ok(new CatalogApprovalSettings(catalog.RequiresApproval, catalog.AllowSelfApproval, published));
    }

    private static CatalogMember ToMember(CatalogMembership membership) =>
        new(membership.Subject, RoleName(membership.Role), membership.GrantedAt);

    /// <summary>API name of a role.</summary>
    /// <param name="role">Role.</param>
    /// <returns><c>approver</c>, <c>editor</c> or <c>viewer</c>.</returns>
    internal static string RoleName(CatalogRole role) => role switch
    {
        CatalogRole.Approver => "approver",
        CatalogRole.Editor => "editor",
        _ => "viewer",
    };
}
