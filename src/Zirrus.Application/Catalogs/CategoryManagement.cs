using Zirrus.Application.Audit;
using Zirrus.Application.Identity;
using Zirrus.Domain.Assets;
using Zirrus.Domain.Catalogs;

namespace Zirrus.Application.Catalogs;

/// <summary>Persistence port for catalog categories and asset assignments.</summary>
public interface ICategoryStore
{
    /// <summary>Lists categories within the specified organization and catalog.</summary>
    Task<IReadOnlyList<Category>> ListAsync(Guid organizationId, Guid catalogId, CancellationToken cancellationToken);

    /// <summary>Loads one category within the organization and catalog.</summary>
    Task<Category?> FindCategoryAsync(Guid organizationId, Guid catalogId, Guid categoryId, CancellationToken cancellationToken);

    /// <summary>Loads a catalog within the organization.</summary>
    Task<Catalog?> FindCatalogAsync(Guid organizationId, Guid catalogId, CancellationToken cancellationToken);

    /// <summary>Loads an asset within the organization and catalog.</summary>
    Task<Asset?> FindAssetAsync(Guid organizationId, Guid catalogId, Guid assetId, CancellationToken cancellationToken);

    /// <summary>Inserts a category, returning false on a duplicate sibling name.</summary>
    Task<bool> TryAddAsync(Category category, CancellationToken cancellationToken);

    /// <summary>Ensures an assignment exists without creating duplicates.</summary>
    Task<bool> AssignAsync(AssetCategory assignment, CancellationToken cancellationToken);

    /// <summary>Lists the categories an asset is assigned to, by name.</summary>
    Task<IReadOnlyList<Category>> ListForAssetAsync(Guid catalogId, Guid assetId, CancellationToken cancellationToken);

    /// <summary>Removes an assignment if it exists (idempotent).</summary>
    Task UnassignAsync(Guid catalogId, Guid assetId, Guid categoryId, CancellationToken cancellationToken);

    /// <summary>
    /// Saves a renamed or moved category. Moves are serialized per catalog and refused when the new
    /// parent is the category itself or one of its descendants.
    /// </summary>
    Task<CategoryWrite> UpdateAsync(Category category, CancellationToken cancellationToken);

    /// <summary>Deletes a leaf category and its asset assignments; refused while it has children.</summary>
    Task<CategoryWrite> DeleteAsync(Category category, CancellationToken cancellationToken);
}

/// <summary>Outcome of a category update or deletion.</summary>
public enum CategoryWrite
{
    /// <summary>Saved.</summary>
    Done,

    /// <summary>The category no longer exists.</summary>
    NotFound,

    /// <summary>A sibling already has this name.</summary>
    NameTaken,

    /// <summary>The new parent is the category or one of its descendants.</summary>
    Cycle,

    /// <summary>The category still has children.</summary>
    HasChildren,
}

/// <summary>Category tree node returned to clients.</summary>
/// <param name="Id">Category identifier.</param>
/// <param name="ParentId">Parent identifier, or null for a root.</param>
/// <param name="Name">Display name.</param>
public sealed record CategoryDetails(Guid Id, Guid? ParentId, string Name);

/// <summary>Catalog-scoped category reads, administrator-only creation and editor assignments.</summary>
/// <param name="store">Category persistence.</param>
/// <param name="access">Catalog authorization.</param>
/// <param name="users">Current user.</param>
/// <param name="organization">Organization context.</param>
/// <param name="time">Time source.</param>
/// <param name="audit">Audit log; entries are committed with the change they describe.</param>
public sealed class CategoryManagement(ICategoryStore store, CatalogAccess access, ICurrentUserAccessor users,
    OrganizationContext organization, TimeProvider time, IAuditLog audit)
{
    /// <summary>Reads the category tree as a flat list of parent-linked nodes.</summary>
    public async Task<OperationResult<IReadOnlyList<CategoryDetails>>> ListAsync(Guid catalogId, CancellationToken cancellationToken)
    {
        if (!await access.CanReadAsync(catalogId, cancellationToken))
        {
            return OperationResult.Fail<IReadOnlyList<CategoryDetails>>(OperationStatus.NotFound, "Catalog not found.");
        }

        var categories = await store.ListAsync(organization.Id, catalogId, cancellationToken);
        return OperationResult.Ok<IReadOnlyList<CategoryDetails>>(categories.Select(ToDetails).ToList());
    }

    /// <summary>Creates a root or child category; existing parent links are immutable in this increment.</summary>
    public async Task<OperationResult<CategoryDetails>> CreateAsync(Guid catalogId, Guid? parentId, string name, CancellationToken cancellationToken)
    {
        if (users.User is not { IsOrganizationAdmin: true })
        {
            return OperationResult.Fail<CategoryDetails>(OperationStatus.Forbidden, "Only administrators can create categories.");
        }

        var catalog = await store.FindCatalogAsync(organization.Id, catalogId, cancellationToken);
        if (catalog is null)
        {
            return OperationResult.Fail<CategoryDetails>(OperationStatus.NotFound, "Catalog not found.");
        }

        Category category;
        try
        {
            if (parentId is { } id)
            {
                var parent = await store.FindCategoryAsync(organization.Id, catalogId, id, cancellationToken);
                if (parent is null)
                {
                    return OperationResult.Fail<CategoryDetails>(OperationStatus.NotFound, "Parent category not found.");
                }

                category = Category.CreateChild(parent, name, time.GetUtcNow());
            }
            else
            {
                category = Category.CreateRoot(catalog, name, time.GetUtcNow());
            }
        }
        catch (ArgumentException ex)
        {
            return OperationResult.Fail<CategoryDetails>(OperationStatus.Invalid, ex.Message);
        }

        audit.Record(new AuditEntry(AuditActions.CategoryCreate, users.User!.Subject, organization.Id, catalogId, category.Id));
        return await store.TryAddAsync(category, cancellationToken)
            ? OperationResult.Ok(ToDetails(category))
            : OperationResult.Fail<CategoryDetails>(OperationStatus.Conflict, "A sibling category with this name exists.");
    }

    /// <summary>Renames a category (administrators); names stay unique among siblings.</summary>
    public Task<OperationResult<CategoryDetails>> RenameAsync(Guid catalogId, Guid categoryId, string name, CancellationToken cancellationToken) =>
        ChangeAsync(catalogId, categoryId, AuditActions.CategoryRename, (category, _) =>
        {
            category.Rename(name);
            return Task.FromResult<string?>(null);
        }, cancellationToken);

    /// <summary>Moves a category under another node of the catalog, or to the root (administrators); never creates a cycle.</summary>
    public Task<OperationResult<CategoryDetails>> MoveAsync(Guid catalogId, Guid categoryId, Guid? parentId, CancellationToken cancellationToken) =>
        ChangeAsync(catalogId, categoryId, AuditActions.CategoryMove, async (category, ct) =>
        {
            Category? parent = null;
            if (parentId is { } id && (parent = await store.FindCategoryAsync(organization.Id, catalogId, id, ct)) is null)
            {
                return "Parent category not found.";
            }

            category.MoveUnder(parent);
            return null;
        }, cancellationToken);

    /// <summary>
    /// Deletes a category without children (administrators). Its asset assignments are removed with it;
    /// the assets themselves are unchanged.
    /// </summary>
    public async Task<OperationResult<CategoryDetails>> DeleteAsync(Guid catalogId, Guid categoryId, CancellationToken cancellationToken)
    {
        var (category, failure) = await FindForAdminAsync(catalogId, categoryId, cancellationToken);
        if (category is null)
        {
            return failure!;
        }

        audit.Record(new AuditEntry(AuditActions.CategoryDelete, users.User!.Subject, organization.Id, catalogId, category.Id, $"parent={category.ParentId}"));
        return ToResult(await store.DeleteAsync(category, cancellationToken), category);
    }

    /// <summary>Assigns an active asset to a category; repeated assignments are idempotent.</summary>
    public async Task<OperationResult<CategoryDetails>> AssignAsync(Guid catalogId, Guid assetId, Guid categoryId, CancellationToken cancellationToken)
    {
        if (!await access.CanReadAsync(catalogId, cancellationToken))
        {
            return OperationResult.Fail<CategoryDetails>(OperationStatus.NotFound, "Catalog not found.");
        }

        if (!await access.CanEditAsync(catalogId, cancellationToken))
        {
            return OperationResult.Fail<CategoryDetails>(OperationStatus.Forbidden, "Editing requires the editor role.");
        }

        var asset = await store.FindAssetAsync(organization.Id, catalogId, assetId, cancellationToken);
        var category = await store.FindCategoryAsync(organization.Id, catalogId, categoryId, cancellationToken);
        if (asset is null || asset.State != AssetState.Active || category is null)
        {
            return OperationResult.Fail<CategoryDetails>(OperationStatus.NotFound, "Active asset or category not found.");
        }

        audit.Record(new AuditEntry(AuditActions.CategoryAssign, access.Subject!, organization.Id, catalogId, asset.Id, $"category={category.Id}"));
        return await store.AssignAsync(AssetCategory.Assign(asset, category, time.GetUtcNow()), cancellationToken)
            ? OperationResult.Ok(ToDetails(category))
            : OperationResult.Fail<CategoryDetails>(OperationStatus.NotFound, "Active asset or category not found.");
    }

    /// <summary>
    /// Lists an asset's categories. Readers see assignments of assets they may see: viewers only active
    /// assets, editors every non-deleted one; anything else is reported as not found.
    /// </summary>
    public async Task<OperationResult<IReadOnlyList<CategoryDetails>>> ListForAssetAsync(Guid catalogId, Guid assetId, CancellationToken cancellationToken)
    {
        if (!await access.CanReadAsync(catalogId, cancellationToken))
        {
            return OperationResult.Fail<IReadOnlyList<CategoryDetails>>(OperationStatus.NotFound, "Catalog not found.");
        }

        var asset = await store.FindAssetAsync(organization.Id, catalogId, assetId, cancellationToken);
        if (asset is null || !asset.IsVisibleTo(await access.CanEditAsync(catalogId, cancellationToken)))
        {
            return OperationResult.Fail<IReadOnlyList<CategoryDetails>>(OperationStatus.NotFound, "Asset not found.");
        }

        var categories = await store.ListForAssetAsync(catalogId, assetId, cancellationToken);
        return OperationResult.Ok<IReadOnlyList<CategoryDetails>>(categories.Select(ToDetails).ToList());
    }

    /// <summary>Removes an asset from a category (editors); removing a missing assignment is not an error.</summary>
    /// <returns>The asset's remaining categories.</returns>
    public async Task<OperationResult<IReadOnlyList<CategoryDetails>>> UnassignAsync(Guid catalogId, Guid assetId, Guid categoryId, CancellationToken cancellationToken)
    {
        if (!await access.CanReadAsync(catalogId, cancellationToken))
        {
            return OperationResult.Fail<IReadOnlyList<CategoryDetails>>(OperationStatus.NotFound, "Catalog not found.");
        }

        if (!await access.CanEditAsync(catalogId, cancellationToken))
        {
            return OperationResult.Fail<IReadOnlyList<CategoryDetails>>(OperationStatus.Forbidden, "Editing requires the editor role.");
        }

        var asset = await store.FindAssetAsync(organization.Id, catalogId, assetId, cancellationToken);
        if (asset is null || !asset.IsVisibleTo(true))
        {
            return OperationResult.Fail<IReadOnlyList<CategoryDetails>>(OperationStatus.NotFound, "Asset not found.");
        }

        audit.Record(new AuditEntry(AuditActions.CategoryUnassign, access.Subject!, organization.Id, catalogId, assetId, $"category={categoryId}"));
        await store.UnassignAsync(catalogId, assetId, categoryId, cancellationToken);
        var remaining = await store.ListForAssetAsync(catalogId, assetId, cancellationToken);
        return OperationResult.Ok<IReadOnlyList<CategoryDetails>>(remaining.Select(ToDetails).ToList());
    }

    private async Task<OperationResult<CategoryDetails>> ChangeAsync(Guid catalogId, Guid categoryId, string action,
        Func<Category, CancellationToken, Task<string?>> change, CancellationToken cancellationToken)
    {
        var (category, failure) = await FindForAdminAsync(catalogId, categoryId, cancellationToken);
        if (category is null)
        {
            return failure!;
        }

        try
        {
            if (await change(category, cancellationToken) is { } notFound)
            {
                return OperationResult.Fail<CategoryDetails>(OperationStatus.NotFound, notFound);
            }
        }
        catch (ArgumentException ex)
        {
            return OperationResult.Fail<CategoryDetails>(OperationStatus.Invalid, ex.Message);
        }

        audit.Record(new AuditEntry(action, users.User!.Subject, organization.Id, catalogId, category.Id, $"parent={category.ParentId}"));
        return ToResult(await store.UpdateAsync(category, cancellationToken), category);
    }

    private async Task<(Category? Category, OperationResult<CategoryDetails>? Failure)> FindForAdminAsync(Guid catalogId, Guid categoryId, CancellationToken cancellationToken)
    {
        if (users.User is not { IsOrganizationAdmin: true })
        {
            return (null, OperationResult.Fail<CategoryDetails>(OperationStatus.Forbidden, "Only administrators can change categories."));
        }

        var category = await store.FindCategoryAsync(organization.Id, catalogId, categoryId, cancellationToken);
        return category is null
            ? (null, OperationResult.Fail<CategoryDetails>(OperationStatus.NotFound, "Category not found."))
            : (category, null);
    }

    private static OperationResult<CategoryDetails> ToResult(CategoryWrite write, Category category) => write switch
    {
        CategoryWrite.Done => OperationResult.Ok(ToDetails(category)),
        CategoryWrite.NameTaken => OperationResult.Fail<CategoryDetails>(OperationStatus.Conflict, "A sibling category with this name exists."),
        CategoryWrite.Cycle => OperationResult.Fail<CategoryDetails>(OperationStatus.Conflict, "A category cannot be moved under one of its descendants."),
        CategoryWrite.HasChildren => OperationResult.Fail<CategoryDetails>(OperationStatus.Conflict, "Delete or move the child categories first."),
        _ => OperationResult.Fail<CategoryDetails>(OperationStatus.NotFound, "Category not found."),
    };

    private static CategoryDetails ToDetails(Category category) => new(category.Id, category.ParentId, category.Name);
}
