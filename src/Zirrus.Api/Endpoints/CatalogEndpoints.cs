using Zirrus.Api.Security;
using Zirrus.Application;
using Zirrus.Application.Assets;
using Zirrus.Application.Catalogs;
using Zirrus.Domain.Catalogs;

namespace Zirrus.Api.Endpoints;

/// <summary>Request to create a catalog.</summary>
/// <param name="Name">Catalog name, 1–200 characters, unique in the organization.</param>
public sealed record CreateCatalogRequest(string Name);

/// <summary>Request to grant or change a catalog role.</summary>
/// <param name="Role">Role: <c>approver</c>, <c>editor</c> or <c>viewer</c>.</param>
public sealed record SetCatalogMemberRequest(string Role);

/// <summary>Request to change catalog settings.</summary>
/// <param name="RequiresApproval">New assets wait for an approver (ADR 0013); null leaves it unchanged.</param>
/// <param name="AllowSelfApproval">Uploaders may approve their own assets; null leaves it unchanged.</param>
public sealed record UpdateCatalogRequest(bool? RequiresApproval = null, bool? AllowSelfApproval = null);

/// <summary>Request to create a category.</summary>
/// <param name="Name">Display name.</param>
/// <param name="ParentId">Parent category, or null for a root.</param>
public sealed record CreateCategoryRequest(string Name, Guid? ParentId = null);

/// <summary>Request to rename a category.</summary>
/// <param name="Name">New display name, unique among siblings.</param>
public sealed record RenameCategoryRequest(string Name);

/// <summary>Request to move a category.</summary>
/// <param name="ParentId">New parent in the same catalog, or null to make it a root.</param>
public sealed record MoveCategoryRequest(Guid? ParentId);

/// <summary>Catalog and role-assignment endpoints.</summary>
internal static class CatalogEndpoints
{
    /// <summary>Maps catalog endpoints on the authenticated <c>/api/v1</c> group.</summary>
    /// <param name="api">Route group.</param>
    public static void MapCatalogEndpoints(this RouteGroupBuilder api)
    {
        var catalogs = api.MapGroup("/catalogs").WithTags("Catalogs");

        // Lists the catalogs the caller may see: all for administrators, granted ones otherwise.
        catalogs.MapGet("/", async (ListCatalogs listCatalogs, CancellationToken cancellationToken) =>
                TypedResults.Ok(await listCatalogs.ExecuteAsync(cancellationToken)))
            .WithName("ListCatalogs")
            .WithSummary("List the catalogs the caller may see, with their access level")
            .WithDescription("Organization administrators see every catalog; other users see the catalogs they hold a role in.");

        var admin = catalogs.MapGroup("/").RequireAuthorization(AuthenticationSetup.OrganizationAdminPolicy);

        catalogs.MapGet("/{catalogId:guid}/metadata-schema", async (Guid catalogId, SchemaAdministration schemas, HttpContext http, CancellationToken cancellationToken) =>
            {
                var result = await schemas.GetAsync(catalogId, cancellationToken);
                if (result.Value is { } schema)
                {
                    http.Response.Headers.ETag = $"\"{schema.Version}\"";
                }

                return ToHttp(result);
            })
            .WithName("GetMetadataSchema")
            .WithSummary("Read the current catalog metadata schema")
            .WithDescription("The ETag carries the version, for If-Match when creating the next version.")
            .Produces<SchemaDetails>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        admin.MapPost("/{catalogId:guid}/metadata-schema", async (Guid catalogId, Zirrus.Domain.Assets.MetadataFieldDefinition[] fields,
                [Microsoft.AspNetCore.Mvc.FromHeader(Name = "If-Match")] string? ifMatch, SchemaAdministration schemas, HttpContext http, CancellationToken cancellationToken) =>
            {
                int? expected = null;
                if (ifMatch is not null)
                {
                    if (!int.TryParse(ifMatch.Trim('"'), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var version))
                    {
                        return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "If-Match must carry the schema ETag.");
                    }

                    expected = version;
                }

                var result = await schemas.CreateAsync(catalogId, fields, expected, cancellationToken);
                if (result.Value is { } schema)
                {
                    http.Response.Headers.ETag = $"\"{schema.Version}\"";
                }

                return ToHttp(result, created: _ => $"/api/v1/catalogs/{catalogId}/metadata-schema");
            })
            .WithName("CreateMetadataSchema")
            .WithSummary("Create the first or the next metadata schema version (organization administrators only)")
            .WithDescription("Without a schema, creates version 1. Afterwards send the current ETag in If-Match: the next version replaces it and migrates existing metadata (removed fields lose their values, fields that become multiple wrap their value in a list). Type changes and multiple-to-single changes are refused with 400; a stale If-Match returns 412.")
            .Produces<SchemaDetails>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed);

        catalogs.MapGet("/{catalogId:guid}/categories", async (Guid catalogId, CategoryManagement categories, CancellationToken cancellationToken) =>
                ToHttp(await categories.ListAsync(catalogId, cancellationToken)))
            .WithName("ListCategories")
            .WithSummary("List the catalog category tree")
            .Produces<IReadOnlyList<CategoryDetails>>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        admin.MapPost("/{catalogId:guid}/categories", async (Guid catalogId, CreateCategoryRequest request,
                CategoryManagement categories, CancellationToken cancellationToken) =>
                ToHttp(await categories.CreateAsync(catalogId, request.ParentId, request.Name, cancellationToken),
                    created: _ => $"/api/v1/catalogs/{catalogId}/categories"))
            .WithName("CreateCategory")
            .WithSummary("Create a root or child category (administrators only)")
            .Produces<CategoryDetails>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        admin.MapPut("/{catalogId:guid}/categories/{categoryId:guid}/name", async (Guid catalogId, Guid categoryId, RenameCategoryRequest request,
                CategoryManagement categories, CancellationToken cancellationToken) =>
                ToHttp(await categories.RenameAsync(catalogId, categoryId, request.Name, cancellationToken)))
            .WithName("RenameCategory")
            .WithSummary("Rename a category (administrators only)")
            .Produces<CategoryDetails>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        admin.MapPut("/{catalogId:guid}/categories/{categoryId:guid}/parent", async (Guid catalogId, Guid categoryId, MoveCategoryRequest request,
                CategoryManagement categories, CancellationToken cancellationToken) =>
                ToHttp(await categories.MoveAsync(catalogId, categoryId, request.ParentId, cancellationToken)))
            .WithName("MoveCategory")
            .WithSummary("Move a category under another one, or to the root (administrators only)")
            .WithDescription("Moving a category under itself or one of its descendants is refused with 409, as is a sibling name clash at the destination.")
            .Produces<CategoryDetails>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        admin.MapDelete("/{catalogId:guid}/categories/{categoryId:guid}", async (Guid catalogId, Guid categoryId,
                CategoryManagement categories, CancellationToken cancellationToken) =>
            {
                var result = await categories.DeleteAsync(catalogId, categoryId, cancellationToken);
                return result.Status == OperationStatus.Ok ? Results.NoContent() : ToHttp(result);
            })
            .WithName("DeleteCategory")
            .WithSummary("Delete a category without children (administrators only)")
            .WithDescription("The category's asset assignments are removed with it; the assets are not changed. A category with children is refused with 409.")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        catalogs.MapPut("/{catalogId:guid}/assets/{assetId:guid}/categories/{categoryId:guid}",
                async (Guid catalogId, Guid assetId, Guid categoryId, CategoryManagement categories, CancellationToken cancellationToken) =>
                    ToHttp(await categories.AssignAsync(catalogId, assetId, categoryId, cancellationToken)))
            .WithName("AssignAssetCategory")
            .WithSummary("Assign an active asset to a category (editors)")
            .Produces<CategoryDetails>()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound);

        catalogs.MapGet("/{catalogId:guid}/assets/{assetId:guid}/categories",
                async (Guid catalogId, Guid assetId, CategoryManagement categories, CancellationToken cancellationToken) =>
                    ToHttp(await categories.ListForAssetAsync(catalogId, assetId, cancellationToken)))
            .WithName("ListAssetCategories")
            .WithSummary("List the categories an asset is assigned to")
            .Produces<IReadOnlyList<CategoryDetails>>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        catalogs.MapDelete("/{catalogId:guid}/assets/{assetId:guid}/categories/{categoryId:guid}",
                async (Guid catalogId, Guid assetId, Guid categoryId, CategoryManagement categories, CancellationToken cancellationToken) =>
                    ToHttp(await categories.UnassignAsync(catalogId, assetId, categoryId, cancellationToken)))
            .WithName("UnassignAssetCategory")
            .WithSummary("Remove an asset from a category (editors); returns the remaining categories")
            .Produces<IReadOnlyList<CategoryDetails>>()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound);

        // Creates a catalog; organization administrators only.
        admin.MapPost("/", async (CreateCatalogRequest request, CatalogAdministration administration, CancellationToken cancellationToken) =>
                ToHttp(await administration.CreateCatalogAsync(request.Name, cancellationToken), created: c => $"/api/v1/catalogs/{c.Id}"))
            .WithName("CreateCatalog")
            .WithSummary("Create a catalog (organization administrators only)")
            .Produces<CatalogSummary>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status409Conflict);

        // Turns the catalog's approval requirement on or off (ADR 0013); organization administrators only.
        admin.MapPatch("/{catalogId:guid}", async (Guid catalogId, UpdateCatalogRequest request, CatalogAdministration administration, CancellationToken cancellationToken) =>
            {
                if (request.RequiresApproval is null && request.AllowSelfApproval is null)
                {
                    return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Nothing to change: send requiresApproval or allowSelfApproval.");
                }

                return ToHttp(await administration.SetApprovalAsync(catalogId, request.RequiresApproval, request.AllowSelfApproval, cancellationToken));
            })
            .WithName("UpdateCatalog")
            .WithSummary("Change catalog settings (organization administrators only)")
            .WithDescription("requiresApproval: newly activated assets wait for an approver before viewers see them; turning it off approves every held asset and reports how many were published. allowSelfApproval: uploaders may approve their own assets (off by default). Omitted fields are unchanged.")
            .Produces<CatalogApprovalSettings>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound);

        // Active assets waiting for review, longest waiting first; editors, approvers and administrators.
        catalogs.MapGet("/{catalogId:guid}/review-queue", async (Guid catalogId, string? cursor, int? limit, ReviewAsset review, CancellationToken cancellationToken) =>
                ToHttp(await review.QueueAsync(catalogId, cursor, limit, cancellationToken)))
            .WithName("GetReviewQueue")
            .WithSummary("List assets waiting for review, longest waiting first (editors)")
            .WithDescription("Cursor pagination as for the asset list; limit 1–200, default 50.")
            .Produces<AssetPage>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound);

        // Lists a catalog's members and their roles; organization administrators only.
        admin.MapGet("/{catalogId:guid}/members", async (Guid catalogId, CatalogAdministration administration, CancellationToken cancellationToken) =>
                ToHttp(await administration.ListMembersAsync(catalogId, cancellationToken)))
            .WithName("ListCatalogMembers")
            .WithSummary("List a catalog's members and their roles (organization administrators only)")
            .Produces<IReadOnlyList<CatalogMember>>()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound);

        // Grants or changes a user's role in a catalog; organization administrators only.
        admin.MapPut("/{catalogId:guid}/members/{subject}", async (Guid catalogId, string subject, SetCatalogMemberRequest request,
                CatalogAdministration administration, CancellationToken cancellationToken) =>
            {
                if (!TryParseRole(request.Role, out var role))
                {
                    return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Role must be 'approver', 'editor' or 'viewer'.");
                }

                return ToHttp(await administration.SetMemberAsync(catalogId, subject, role, cancellationToken));
            })
            .WithName("SetCatalogMember")
            .WithSummary("Grant or change a user's role in a catalog (organization administrators only)")
            .Produces<CatalogMember>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound);

        // Removes a user's role in a catalog; organization administrators only.
        admin.MapDelete("/{catalogId:guid}/members/{subject}", async (Guid catalogId, string subject,
                CatalogAdministration administration, CancellationToken cancellationToken) =>
            {
                var result = await administration.RemoveMemberAsync(catalogId, subject, cancellationToken);
                return result.Status == OperationStatus.Ok ? Results.NoContent() : ToHttp(result);
            })
            .WithName("RemoveCatalogMember")
            .WithSummary("Remove a user's role in a catalog (organization administrators only)")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound);
    }

    private static bool TryParseRole(string? value, out CatalogRole role)
    {
        role = CatalogRole.Viewer;
        switch (value?.ToUpperInvariant())
        {
            case "EDITOR":
                role = CatalogRole.Editor;
                return true;
            case "APPROVER":
                role = CatalogRole.Approver;
                return true;
            case "VIEWER":
                return true;
            default:
                return false;
        }
    }

    private static IResult ToHttp<T>(OperationResult<T> result, Func<T, string>? created = null) => result.Status switch
    {
        OperationStatus.Ok when created is not null => Results.Created(created(result.Value!), result.Value),
        OperationStatus.Ok => Results.Ok(result.Value),
        OperationStatus.Forbidden => Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: result.Error),
        OperationStatus.NotFound => Results.Problem(statusCode: StatusCodes.Status404NotFound, title: result.Error),
        OperationStatus.Conflict => Results.Problem(statusCode: StatusCodes.Status409Conflict, title: result.Error),
        OperationStatus.PreconditionFailed => Results.Problem(statusCode: StatusCodes.Status412PreconditionFailed, title: result.Error),
        _ => Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: result.Error),
    };
}
