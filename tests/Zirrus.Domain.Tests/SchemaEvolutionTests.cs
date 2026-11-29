using Zirrus.Domain.Assets;
using Zirrus.Domain.Catalogs;

namespace Zirrus.Domain.Tests;

/// <summary>ADR 0012: which schema changes a new version may make, and the migration each implies.</summary>
public sealed class SchemaEvolutionTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);
    private static readonly Catalog Catalog = Catalog.Create(Guid.NewGuid(), "Press", Now);
    private static readonly MetadataSchema V1 = MetadataSchema.Create(Catalog, 1,
    [
        new("title", "Title", MetadataFieldType.Text, Required: true),
        new("tags", "Tags", MetadataFieldType.Keyword),
        new("people", "People", MetadataFieldType.Text, Multiple: true),
        new("legacy", "Legacy", MetadataFieldType.Number),
    ], Now);

    [Fact]
    public void Compatible_changes_produce_the_next_version_and_its_migration()
    {
        var (v2, migration) = MetadataSchema.Evolve(Catalog, V1,
        [
            new("tags", "Keywords", MetadataFieldType.Keyword, Multiple: true),
            new("title", "Headline", MetadataFieldType.Text),
            new("people", "People", MetadataFieldType.Text, Required: true, Multiple: true),
            new("credit", "Credit", MetadataFieldType.Text, Required: true),
        ], Now);

        Assert.Equal(2, v2.Version);
        Assert.Equal(["tags", "title", "people", "credit"], v2.Fields.Select(f => f.Key));
        Assert.Equal(["legacy"], migration.RemovedKeys);
        Assert.Equal(["tags"], migration.WrappedKeys);
    }

    [Fact]
    public void Categories_move_only_within_their_catalog()
    {
        var root = Category.CreateRoot(Catalog, "Root", Now);
        var child = Category.CreateChild(root, "Child", Now);
        var foreign = Category.CreateRoot(Catalog.Create(Guid.NewGuid(), "Archive", Now), "Foreign", Now);
        Assert.Throws<ArgumentException>(() => child.MoveUnder(child));
        Assert.Throws<ArgumentException>(() => child.MoveUnder(foreign));
        child.MoveUnder(null);
        Assert.Null(child.ParentId);
        child.Rename(" Renamed ");
        Assert.Equal("Renamed", child.Name);
    }

    [Theory]
    [InlineData("tags", MetadataFieldType.Text, false)]     // type change
    [InlineData("people", MetadataFieldType.Text, false)]   // multiple to single
    public void Lossy_changes_are_refused(string key, MetadataFieldType type, bool multiple)
    {
        var fields = V1.Fields.Select(f => f.Key == key
            ? new MetadataFieldDefinition(f.Key, f.Label, type, f.Required, multiple)
            : new MetadataFieldDefinition(f.Key, f.Label, f.Type, f.Required, f.Multiple)).ToList();
        Assert.Throws<ArgumentException>(() => MetadataSchema.Evolve(Catalog, V1, fields, Now));
    }
}
