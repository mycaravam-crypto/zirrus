using Zirrus.Application;
using Zirrus.Application.Catalogs;
using Zirrus.Application.Identity;
using Zirrus.Domain.Catalogs;
using Zirrus.Domain.Assets;

namespace Zirrus.Domain.Tests;

/// <summary>Unit tests for the catalog permission rules (security.md matrix), with in-memory ports.</summary>
public sealed class CatalogAccessTests
{
    private static readonly OrganizationContext Organization = new(Guid.NewGuid());
    private static readonly DateTimeOffset Now = new(2026, 11, 26, 12, 0, 0, TimeSpan.Zero);
    private static readonly CurrentUser Admin = new("admin-1", "Admin", IsOrganizationAdmin: true);
    private static readonly CurrentUser Editor = new("editor-1", "Editor", IsOrganizationAdmin: false);
    private static readonly CurrentUser Viewer = new("viewer-1", "Viewer", IsOrganizationAdmin: false);
    private static readonly CurrentUser Outsider = new("outsider-1", "Outsider", IsOrganizationAdmin: false);

    private readonly InMemoryCatalogs _catalogs = new();
    private readonly Catalog _press;
    private readonly Catalog _archive;

    public CatalogAccessTests()
    {
        _press = Catalog.Create(Organization.Id, "Press", Now);
        _archive = Catalog.Create(Organization.Id, "Archive", Now);
        _catalogs.Add(_press);
        _catalogs.Add(_archive);
        _catalogs.Add(CatalogMembership.Grant(_press, Editor.Subject, CatalogRole.Editor, Now));
        _catalogs.Add(CatalogMembership.Grant(_press, Viewer.Subject, CatalogRole.Viewer, Now));
    }

    [Fact]
    public async Task Admin_lists_all_catalogs_of_the_organization()
    {
        var result = await List(Admin);
        Assert.Equal(["Archive", "Press"], result.Select(c => c.Name));
        Assert.All(result, c => Assert.Equal("admin", c.Access));
    }

    [Fact]
    public async Task Members_list_only_granted_catalogs_with_their_role()
    {
        Assert.Equal([("Press", "editor")], (await List(Editor)).Select(c => (c.Name, c.Access)));
        Assert.Equal([("Press", "viewer")], (await List(Viewer)).Select(c => (c.Name, c.Access)));
        Assert.Empty(await List(Outsider));
    }

    [Fact]
    public async Task Anonymous_callers_see_nothing() => Assert.Empty(await List(null));

    [Theory]
    [InlineData("admin", true, true)]
    [InlineData("editor", true, true)]
    [InlineData("viewer", true, false)]
    [InlineData("outsider", false, false)]
    [InlineData("anonymous", false, false)]
    public async Task Catalog_access_follows_the_matrix(string who, bool canRead, bool canEdit)
    {
        var access = new CatalogAccess(_catalogs, Users(UserFor(who)), Organization);
        Assert.Equal(canRead, await access.CanReadAsync(_press.Id, CancellationToken.None));
        Assert.Equal(canEdit, await access.CanEditAsync(_press.Id, CancellationToken.None));
    }

    [Fact]
    public async Task Admin_has_no_access_to_a_catalog_that_does_not_exist()
    {
        var access = new CatalogAccess(_catalogs, Users(Admin), Organization);
        Assert.False(await access.CanReadAsync(Guid.NewGuid(), CancellationToken.None));
    }

    [Fact]
    public async Task Only_admins_create_catalogs()
    {
        Assert.Equal(OperationStatus.Forbidden, (await Admin_(Editor).CreateCatalogAsync("New", CancellationToken.None)).Status);
        Assert.Equal(OperationStatus.Forbidden, (await Admin_(null).CreateCatalogAsync("New", CancellationToken.None)).Status);

        var created = await Admin_(Admin).CreateCatalogAsync("  New  ", CancellationToken.None);
        Assert.Equal(OperationStatus.Ok, created.Status);
        Assert.Equal("New", created.Value!.Name);
    }

    [Fact]
    public async Task Catalog_creation_rejects_invalid_and_duplicate_names()
    {
        Assert.Equal(OperationStatus.Invalid, (await Admin_(Admin).CreateCatalogAsync(" ", CancellationToken.None)).Status);
        Assert.Equal(OperationStatus.Conflict, (await Admin_(Admin).CreateCatalogAsync("Press", CancellationToken.None)).Status);
    }

    [Fact]
    public async Task Admin_grants_changes_and_removes_roles()
    {
        var administration = Admin_(Admin);
        var granted = await administration.SetMemberAsync(_archive.Id, Outsider.Subject, CatalogRole.Viewer, CancellationToken.None);
        Assert.Equal(("viewer", OperationStatus.Ok), (granted.Value!.Role, granted.Status));
        Assert.Equal([("Archive", "viewer")], (await List(Outsider)).Select(c => (c.Name, c.Access)));

        var changed = await administration.SetMemberAsync(_archive.Id, Outsider.Subject, CatalogRole.Editor, CancellationToken.None);
        Assert.Equal("editor", changed.Value!.Role);
        Assert.Contains((Outsider.Subject, "editor"), (await administration.ListMembersAsync(_archive.Id, CancellationToken.None)).Value!.Select(m => (m.Subject, m.Role)));

        Assert.Equal(OperationStatus.Ok, (await administration.RemoveMemberAsync(_archive.Id, Outsider.Subject, CancellationToken.None)).Status);
        Assert.Empty(await List(Outsider));
        Assert.Equal(OperationStatus.NotFound, (await administration.RemoveMemberAsync(_archive.Id, Outsider.Subject, CancellationToken.None)).Status);
    }

    [Fact]
    public async Task Role_management_is_admin_only_and_checks_inputs()
    {
        Assert.Equal(OperationStatus.Forbidden, (await Admin_(Editor).SetMemberAsync(_press.Id, "x", CatalogRole.Viewer, CancellationToken.None)).Status);
        Assert.Equal(OperationStatus.Forbidden, (await Admin_(Viewer).RemoveMemberAsync(_press.Id, Viewer.Subject, CancellationToken.None)).Status);
        Assert.Equal(OperationStatus.NotFound, (await Admin_(Admin).SetMemberAsync(Guid.NewGuid(), "x", CatalogRole.Viewer, CancellationToken.None)).Status);
        Assert.Equal(OperationStatus.Invalid, (await Admin_(Admin).SetMemberAsync(_press.Id, " padded ", CatalogRole.Viewer, CancellationToken.None)).Status);
        Assert.Equal(OperationStatus.Invalid, (await Admin_(Admin).SetMemberAsync(_press.Id, Editor.Subject, (CatalogRole)42, CancellationToken.None)).Status);
        Assert.Equal(OperationStatus.Forbidden, (await Admin_(Editor).ListMembersAsync(_press.Id, CancellationToken.None)).Status);
        Assert.Equal(OperationStatus.NotFound, (await Admin_(Admin).ListMembersAsync(Guid.NewGuid(), CancellationToken.None)).Status);
    }

    [Fact]
    public async Task Schema_administration_validates_access_input_and_conflicts()
    {
        var store = new SchemaMemory(_press);
        SchemaAdministration Service(CurrentUser? user) => new(store, new CatalogAccess(_catalogs, Users(user), Organization), Users(user), Organization, new FixedTime(Now), _audit);
        var ct = TestContext.Current.CancellationToken;
        var fields = new[] { new MetadataFieldDefinition("title", "Title", MetadataFieldType.Text) };
        Assert.Equal(OperationStatus.NotFound, (await Service(Outsider).GetAsync(_press.Id, ct)).Status);
        Assert.Equal(0, (await Service(Viewer).GetAsync(_press.Id, ct)).Value!.Version);
        Assert.Equal(OperationStatus.Forbidden, (await Service(Editor).CreateAsync(_press.Id, fields, null, ct)).Status);
        Assert.Equal(OperationStatus.Forbidden, (await Service(null).CreateAsync(_press.Id, fields, null, ct)).Status);
        Assert.Equal(OperationStatus.NotFound, (await Service(Admin).CreateAsync(_archive.Id, fields, null, ct)).Status);
        Assert.Equal(OperationStatus.Invalid, (await Service(Admin).CreateAsync(_press.Id, null, null, ct)).Status);
        Assert.Equal(OperationStatus.Invalid, (await Service(Admin).CreateAsync(_press.Id, [null!], null, ct)).Status);
        Assert.Equal(OperationStatus.Invalid, (await Service(Admin).CreateAsync(_press.Id, [new("INVALID!", "Title", MetadataFieldType.Text)], null, ct)).Status);
        store.RejectInsert = true;
        Assert.Equal(OperationStatus.Conflict, (await Service(Admin).CreateAsync(_press.Id, fields, null, ct)).Status);
        store.RejectInsert = false;
        Assert.Equal(OperationStatus.Ok, (await Service(Admin).CreateAsync(_press.Id, fields, null, ct)).Status);
        Assert.Equal(1, (await Service(Viewer).GetAsync(_press.Id, ct)).Value!.Version);
        Assert.Equal(OperationStatus.Conflict, (await Service(Admin).CreateAsync(_press.Id, fields, null, ct)).Status);
        Assert.Equal(OperationStatus.PreconditionFailed, (await Service(Admin).CreateAsync(_press.Id, fields, 0, ct)).Status);
        Assert.Equal(OperationStatus.Invalid, (await Service(Admin).CreateAsync(_press.Id, [new("title", "Title", MetadataFieldType.Number)], 1, ct)).Status);
        store.RejectInsert = true;
        Assert.Equal(OperationStatus.PreconditionFailed, (await Service(Admin).CreateAsync(_press.Id, fields, 1, ct)).Status);
        store.RejectInsert = false;
        Assert.Equal(OperationStatus.Ok, (await Service(Admin).CreateAsync(_press.Id, [new("title", "Title", MetadataFieldType.Text, Multiple: true)], 1, ct)).Status);
        Assert.Equal(["title"], store.Migration!.WrappedKeys);
        Assert.Equal(2, (await Service(Viewer).GetAsync(_press.Id, ct)).Value!.Version);
        Assert.Equal(OperationStatus.Conflict, (await Service(Admin).CreateAsync(_press.Id, fields, null, ct)).Status);
    }

    [Fact]
    public async Task Category_maintenance_is_admin_only_and_maps_store_outcomes()
    {
        var store = new CategoryMemory(_press);
        CategoryManagement Service(CurrentUser? user) => new(store, new CatalogAccess(_catalogs, Users(user), Organization), Users(user), Organization, new FixedTime(Now), _audit);
        var ct = TestContext.Current.CancellationToken;
        var root = (await Service(Admin).CreateAsync(_press.Id, null, "Root", ct)).Value!;
        var other = (await Service(Admin).CreateAsync(_press.Id, null, "Other", ct)).Value!;

        Assert.Equal(OperationStatus.Forbidden, (await Service(Editor).RenameAsync(_press.Id, root.Id, "X", ct)).Status);
        Assert.Equal(OperationStatus.Forbidden, (await Service(Editor).MoveAsync(_press.Id, root.Id, null, ct)).Status);
        Assert.Equal(OperationStatus.Forbidden, (await Service(Editor).DeleteAsync(_press.Id, root.Id, ct)).Status);
        Assert.Equal(OperationStatus.NotFound, (await Service(Admin).RenameAsync(_press.Id, Guid.NewGuid(), "X", ct)).Status);
        Assert.Equal(OperationStatus.NotFound, (await Service(Admin).DeleteAsync(_press.Id, Guid.NewGuid(), ct)).Status);
        Assert.Equal(OperationStatus.NotFound, (await Service(Admin).MoveAsync(_press.Id, root.Id, Guid.NewGuid(), ct)).Status);
        Assert.Equal(OperationStatus.Invalid, (await Service(Admin).RenameAsync(_press.Id, root.Id, " ", ct)).Status);
        Assert.Equal(OperationStatus.Invalid, (await Service(Admin).MoveAsync(_press.Id, root.Id, root.Id, ct)).Status);
        Assert.Equal("Renamed", (await Service(Admin).RenameAsync(_press.Id, root.Id, "Renamed", ct)).Value!.Name);
        Assert.Equal(other.Id, (await Service(Admin).MoveAsync(_press.Id, root.Id, other.Id, ct)).Value!.ParentId);
        Assert.Null((await Service(Admin).MoveAsync(_press.Id, root.Id, null, ct)).Value!.ParentId);
        Assert.Equal(OperationStatus.Ok, (await Service(Admin).DeleteAsync(_press.Id, root.Id, ct)).Status);

        foreach (var (write, status) in new[]
        {
            (CategoryWrite.NameTaken, OperationStatus.Conflict),
            (CategoryWrite.Cycle, OperationStatus.Conflict),
            (CategoryWrite.HasChildren, OperationStatus.Conflict),
            (CategoryWrite.NotFound, OperationStatus.NotFound),
        })
        {
            store.NextWrite = write;
            Assert.Equal(status, (await Service(Admin).MoveAsync(_press.Id, root.Id, other.Id, ct)).Status);
            Assert.Equal(status, (await Service(Admin).DeleteAsync(_press.Id, root.Id, ct)).Status);
        }
    }

    [Fact]
    public async Task Category_management_validates_access_parent_and_assignment()
    {
        var store = new CategoryMemory(_press);
        CategoryManagement Service(CurrentUser? user) => new(store, new CatalogAccess(_catalogs, Users(user), Organization), Users(user), Organization, new FixedTime(Now), _audit);
        var ct = TestContext.Current.CancellationToken;
        Assert.Equal(OperationStatus.NotFound, (await Service(Outsider).ListAsync(_press.Id, ct)).Status);
        Assert.Empty((await Service(Viewer).ListAsync(_press.Id, ct)).Value!);
        Assert.Equal(OperationStatus.Forbidden, (await Service(Editor).CreateAsync(_press.Id, null, "Root", ct)).Status);
        Assert.Equal(OperationStatus.Forbidden, (await Service(null).CreateAsync(_press.Id, null, "Root", ct)).Status);
        Assert.Equal(OperationStatus.NotFound, (await Service(Admin).CreateAsync(_archive.Id, null, "Root", ct)).Status);
        Assert.Equal(OperationStatus.NotFound, (await Service(Admin).CreateAsync(_press.Id, Guid.NewGuid(), "Child", ct)).Status);
        Assert.Equal(OperationStatus.Invalid, (await Service(Admin).CreateAsync(_press.Id, null, " ", ct)).Status);
        var root = (await Service(Admin).CreateAsync(_press.Id, null, "Root", ct)).Value!;
        var child = (await Service(Admin).CreateAsync(_press.Id, root.Id, "Child", ct)).Value!;
        Assert.Equal(root.Id, child.ParentId);
        Assert.Equal(2, (await Service(Viewer).ListAsync(_press.Id, ct)).Value!.Count);
        Assert.Equal(OperationStatus.Conflict, (await Service(Admin).CreateAsync(_press.Id, null, "Root", ct)).Status);
        var asset = Asset.Start(_press, "photo.jpg", "image/jpeg", Editor.Subject, Now);
        store.Asset = asset;
        Assert.Equal(OperationStatus.NotFound, (await Service(Outsider).AssignAsync(_press.Id, asset.Id, root.Id, ct)).Status);
        Assert.Equal(OperationStatus.Forbidden, (await Service(Viewer).AssignAsync(_press.Id, asset.Id, root.Id, ct)).Status);
        Assert.Equal(OperationStatus.NotFound, (await Service(Editor).AssignAsync(_press.Id, Guid.NewGuid(), root.Id, ct)).Status);
        Assert.Equal(OperationStatus.NotFound, (await Service(Editor).AssignAsync(_press.Id, asset.Id, root.Id, ct)).Status);
        asset.MarkStored(new string('a', 64), 4, Now);
        asset.BeginProcessing(Now);
        asset.Activate(Now);
        Assert.Equal(OperationStatus.NotFound, (await Service(Editor).AssignAsync(_press.Id, asset.Id, Guid.NewGuid(), ct)).Status);
        store.RejectAssignment = true;
        Assert.Equal(OperationStatus.NotFound, (await Service(Editor).AssignAsync(_press.Id, asset.Id, root.Id, ct)).Status);
        store.RejectAssignment = false;
        Assert.Equal(OperationStatus.Ok, (await Service(Editor).AssignAsync(_press.Id, asset.Id, root.Id, ct)).Status);
        Assert.Equal(OperationStatus.Ok, (await Service(Editor).AssignAsync(_press.Id, asset.Id, child.Id, ct)).Status);

        // Listing: readers of the catalog see the active asset's categories; outsiders and unknown assets get 404.
        Assert.Equal(["Child", "Root"], (await Service(Viewer).ListForAssetAsync(_press.Id, asset.Id, ct)).Value!.Select(c => c.Name));
        Assert.Equal(OperationStatus.NotFound, (await Service(Outsider).ListForAssetAsync(_press.Id, asset.Id, ct)).Status);
        Assert.Equal(OperationStatus.NotFound, (await Service(Viewer).ListForAssetAsync(_press.Id, Guid.NewGuid(), ct)).Status);

        // Removal: editors only; idempotent; returns what remains.
        Assert.Equal(OperationStatus.NotFound, (await Service(Outsider).UnassignAsync(_press.Id, asset.Id, root.Id, ct)).Status);
        Assert.Equal(OperationStatus.Forbidden, (await Service(Viewer).UnassignAsync(_press.Id, asset.Id, root.Id, ct)).Status);
        Assert.Equal(OperationStatus.NotFound, (await Service(Editor).UnassignAsync(_press.Id, Guid.NewGuid(), root.Id, ct)).Status);
        Assert.Equal(["Child"], (await Service(Editor).UnassignAsync(_press.Id, asset.Id, root.Id, ct)).Value!.Select(c => c.Name));
        Assert.Equal(["Child"], (await Service(Editor).UnassignAsync(_press.Id, asset.Id, root.Id, ct)).Value!.Select(c => c.Name));

        // A viewer cannot see the categories of an asset that is no longer active.
        asset.MarkForDeletion(Now);
        Assert.Equal(OperationStatus.NotFound, (await Service(Viewer).ListForAssetAsync(_press.Id, asset.Id, ct)).Status);
    }

    [Fact]
    public async Task Approval_settings_are_admin_only_and_unknown_catalogs_are_not_found()
    {
        Assert.Equal(OperationStatus.Forbidden, (await Admin_(Editor).SetApprovalAsync(_press.Id, true, null, Ct)).Status);
        Assert.Equal(OperationStatus.Forbidden, (await Admin_(null).SetApprovalAsync(_press.Id, null, true, Ct)).Status);
        Assert.Equal(OperationStatus.NotFound, (await Admin_(Admin).SetApprovalAsync(Guid.NewGuid(), true, null, Ct)).Status);
        Assert.Equal((0, false, false), (_catalogs.ApprovalSaves, _press.RequiresApproval, _press.AllowSelfApproval));
        Assert.Empty(_audit.Entries);
    }

    [Fact]
    public async Task An_unchanged_or_empty_approval_setting_saves_and_audits_nothing()
    {
        var unchanged = await Admin_(Admin).SetApprovalAsync(_press.Id, false, false, Ct);
        Assert.Equal((false, false, 0), (unchanged.Value!.RequiresApproval, unchanged.Value.AllowSelfApproval, unchanged.Value.PublishedAssets));
        Assert.Equal(OperationStatus.Ok, (await Admin_(Admin).SetApprovalAsync(_press.Id, null, null, Ct)).Status);
        Assert.Equal(0, _catalogs.ApprovalSaves);
        Assert.Empty(_audit.Entries);
    }

    [Fact]
    public async Task Turning_approval_off_reports_the_published_assets_and_each_change_is_audited()
    {
        _catalogs.HeldAssets = 3;
        var on = await Admin_(Admin).SetApprovalAsync(_press.Id, true, null, Ct);
        Assert.Equal((true, 0), (on.Value!.RequiresApproval, on.Value.PublishedAssets));

        var off = await Admin_(Admin).SetApprovalAsync(_press.Id, false, null, Ct);
        Assert.Equal((false, 3), (off.Value!.RequiresApproval, off.Value.PublishedAssets));
        Assert.Equal(2, _catalogs.ApprovalSaves);
        Assert.Equal(["requires_approval=true", "requires_approval=false"], _audit.Entries.Select(e => e.Detail));
        Assert.All(_audit.Entries, e => Assert.Equal((Application.Audit.AuditActions.CatalogApprovalUpdate, _press.Id), (e.Action, e.CatalogId!.Value)));
    }

    [Fact]
    public async Task Self_approval_changes_alone_publish_nothing_and_are_audited_separately()
    {
        _catalogs.HeldAssets = 3;
        var allowed = await Admin_(Admin).SetApprovalAsync(_press.Id, null, true, Ct);
        Assert.Equal((false, true, 0), (allowed.Value!.RequiresApproval, allowed.Value.AllowSelfApproval, allowed.Value.PublishedAssets));
        Assert.True(_press.AllowSelfApproval);

        var both = await Admin_(Admin).SetApprovalAsync(_press.Id, true, false, Ct);
        Assert.Equal((true, false), (both.Value!.RequiresApproval, both.Value.AllowSelfApproval));
        Assert.Equal(
            [
                (Application.Audit.AuditActions.CatalogSelfApprovalUpdate, "allow_self_approval=true"),
                (Application.Audit.AuditActions.CatalogApprovalUpdate, "requires_approval=true"),
                (Application.Audit.AuditActions.CatalogSelfApprovalUpdate, "allow_self_approval=false"),
            ],
            _audit.Entries.Select(e => (e.Action, e.Detail)));
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Successful_administration_is_audited_with_actor_and_target()
    {
        var ct = TestContext.Current.CancellationToken;
        var created = await Admin_(Admin).CreateCatalogAsync("Audited", ct);
        await Admin_(Admin).SetMemberAsync(_press.Id, "erin", CatalogRole.Editor, ct);
        await Admin_(Admin).RemoveMemberAsync(_press.Id, "erin", ct);
        await Admin_(Editor).CreateCatalogAsync("Denied", ct); // forbidden: nothing is recorded
        Assert.Equal(
            [
                (Application.Audit.AuditActions.CatalogCreate, created.Value!.Id, (string?)null),
                (Application.Audit.AuditActions.MemberGrant, _press.Id, "subject=erin; role=editor"),
                (Application.Audit.AuditActions.MemberRevoke, _press.Id, "subject=erin"),
            ],
            _audit.Entries.Select(e => (e.Action, e.CatalogId!.Value, e.Detail)));
        Assert.All(_audit.Entries, e => Assert.Equal((Admin.Subject, Organization.Id), (e.Actor, e.OrganizationId)));
    }

    private sealed class SchemaMemory(Catalog catalog) : ISchemaStore
    {
        private MetadataSchema? _schema;
        public bool RejectInsert { get; set; }
        public Task<Catalog?> FindCatalogAsync(Guid organizationId, Guid catalogId, CancellationToken cancellationToken) =>
            Task.FromResult<Catalog?>(catalog.Id == catalogId && catalog.OrganizationId == organizationId ? catalog : null);
        public Task<MetadataSchema?> FindLatestAsync(Guid organizationId, Guid catalogId, CancellationToken cancellationToken) => Task.FromResult(_schema);
        public SchemaMigration? Migration { get; private set; }
        public Task<bool> TryAddAsync(MetadataSchema schema, SchemaMigration? migration, CancellationToken cancellationToken)
        {
            if (RejectInsert) return Task.FromResult(false);
            _schema = schema;
            Migration = migration;
            return Task.FromResult(true);
        }
    }

    private sealed class CategoryMemory(Catalog catalog) : ICategoryStore
    {
        private readonly List<Category> _nodes = [];
        public Asset? Asset { get; set; }
        public bool RejectAssignment { get; set; }
        public Task<IReadOnlyList<Category>> ListAsync(Guid organizationId, Guid catalogId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<Category>>(_nodes);
        public Task<Category?> FindCategoryAsync(Guid organizationId, Guid catalogId, Guid categoryId, CancellationToken cancellationToken) =>
            Task.FromResult(_nodes.SingleOrDefault(c => c.Id == categoryId));
        public Task<Catalog?> FindCatalogAsync(Guid organizationId, Guid catalogId, CancellationToken cancellationToken) =>
            Task.FromResult<Catalog?>(catalog.Id == catalogId && catalog.OrganizationId == organizationId ? catalog : null);
        public Task<Asset?> FindAssetAsync(Guid organizationId, Guid catalogId, Guid assetId, CancellationToken cancellationToken) =>
            Task.FromResult(Asset?.Id == assetId ? Asset : null);
        public Task<bool> TryAddAsync(Category category, CancellationToken cancellationToken)
        {
            if (_nodes.Any(c => c.ParentId == category.ParentId && c.Name == category.Name)) return Task.FromResult(false);
            _nodes.Add(category);
            return Task.FromResult(true);
        }
        public HashSet<Guid> Assigned { get; } = [];
        public Task<bool> AssignAsync(AssetCategory assignment, CancellationToken cancellationToken)
        {
            if (RejectAssignment) return Task.FromResult(false);
            Assigned.Add(assignment.CategoryId);
            return Task.FromResult(true);
        }
        public Task<IReadOnlyList<Category>> ListForAssetAsync(Guid catalogId, Guid assetId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<Category>>(_nodes.Where(c => Asset?.Id == assetId && Assigned.Contains(c.Id)).OrderBy(c => c.Name).ToList());
        public Task UnassignAsync(Guid catalogId, Guid assetId, Guid categoryId, CancellationToken cancellationToken)
        {
            Assigned.Remove(categoryId);
            return Task.CompletedTask;
        }
        public CategoryWrite NextWrite { get; set; } = CategoryWrite.Done;
        public Task<CategoryWrite> UpdateAsync(Category category, CancellationToken cancellationToken) => Task.FromResult(NextWrite);
        public Task<CategoryWrite> DeleteAsync(Category category, CancellationToken cancellationToken) => Task.FromResult(NextWrite);
    }

    private Task<IReadOnlyList<CatalogSummary>> List(CurrentUser? user) =>
        new ListCatalogs(_catalogs, Users(user), Organization).ExecuteAsync(CancellationToken.None);

    private CatalogAdministration Admin_(CurrentUser? user) =>
        new(_catalogs, Users(user), Organization, new FixedTime(Now), _audit);

    private readonly RecordingAudit _audit = new();

    private static CurrentUser? UserFor(string who) => who switch
    {
        "admin" => Admin,
        "editor" => Editor,
        "viewer" => Viewer,
        "outsider" => Outsider,
        _ => null,
    };

    private static ICurrentUserAccessor Users(CurrentUser? user) => new StaticUser(user);

    private sealed class StaticUser(CurrentUser? user) : ICurrentUserAccessor
    {
        public CurrentUser? User { get; } = user;
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    /// <summary>In-memory implementation of both catalog ports.</summary>
    private sealed class InMemoryCatalogs : ICatalogReader, ICatalogStore
    {
        private readonly List<Catalog> _catalogs = [];
        private readonly List<CatalogMembership> _memberships = [];

        public Task<IReadOnlyList<(Guid Id, string Name, DateTimeOffset CreatedAt, CatalogRole? Role, bool RequiresApproval, bool AllowSelfApproval)>> ListAsync(
            Guid organizationId, string? subject, CancellationToken cancellationToken)
        {
            IReadOnlyList<(Guid, string, DateTimeOffset, CatalogRole?, bool, bool)> rows = _catalogs
                .Where(c => c.OrganizationId == organizationId)
                .Select(c => (c, role: _memberships.FirstOrDefault(m => m.CatalogId == c.Id && m.Subject == subject)?.Role))
                .Where(x => subject is null || x.role is not null)
                .OrderBy(x => x.c.Name, StringComparer.Ordinal)
                .Select(x => (x.c.Id, x.c.Name, x.c.CreatedAt, x.role, x.c.RequiresApproval, x.c.AllowSelfApproval))
                .ToList();
            return Task.FromResult(rows);
        }

        public Task<CatalogRole?> FindRoleAsync(Guid organizationId, Guid catalogId, string subject, CancellationToken cancellationToken) =>
            Task.FromResult(_memberships.FirstOrDefault(m => m.OrganizationId == organizationId && m.CatalogId == catalogId && m.Subject == subject)?.Role);

        public Task<bool> ExistsAsync(Guid organizationId, Guid catalogId, CancellationToken cancellationToken) =>
            Task.FromResult(_catalogs.Any(c => c.OrganizationId == organizationId && c.Id == catalogId));

        public Task<Catalog?> FindAsync(Guid organizationId, Guid catalogId, CancellationToken cancellationToken) =>
            Task.FromResult(_catalogs.FirstOrDefault(c => c.OrganizationId == organizationId && c.Id == catalogId));

        public Task<bool> NameExistsAsync(Guid organizationId, string name, CancellationToken cancellationToken) =>
            Task.FromResult(_catalogs.Any(c => c.OrganizationId == organizationId && c.Name == name));

        public Task<CatalogMembership?> FindMembershipAsync(Catalog catalog, string subject, CancellationToken cancellationToken) =>
            Task.FromResult(_memberships.FirstOrDefault(m => m.CatalogId == catalog.Id && m.Subject == subject));

        public Task<IReadOnlyList<CatalogMembership>> ListMembershipsAsync(Catalog catalog, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<CatalogMembership>>(_memberships.Where(m => m.CatalogId == catalog.Id).OrderBy(m => m.Subject, StringComparer.Ordinal).ToList());

        public void Add(Catalog catalog) => _catalogs.Add(catalog);

        public void Add(CatalogMembership membership) => _memberships.Add(membership);

        public void Remove(CatalogMembership membership) => _memberships.Remove(membership);

        public Task SaveChangesAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public int ApprovalSaves { get; private set; }

        public int HeldAssets { get; set; }

        public Task<int> SaveApprovalSettingAsync(Catalog catalog, bool requirementChanged, DateTimeOffset now, CancellationToken cancellationToken)
        {
            ApprovalSaves++;
            return Task.FromResult(requirementChanged && !catalog.RequiresApproval ? HeldAssets : 0);
        }
    }
}
