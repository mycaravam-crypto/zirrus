using Zirrus.Domain.Assets;

namespace Zirrus.Application.Assets;

/// <summary>Bounded search criteria for the catalog asset list.</summary>
/// <param name="Text">Optional full-text search term, at most 200 characters.</param>
/// <param name="CategoryId">Optional exact category identifier.</param>
/// <param name="MetadataJson">Optional JSON object containment filter, at most 4096 characters.</param>
/// <param name="MinRating">Optional minimum average rating, 1–5 stars; unrated assets never match.</param>
/// <param name="ReviewStatus">Optional review status; viewers only ever see published statuses.</param>
public sealed record AssetSearchFilter(string? Text, Guid? CategoryId, string? MetadataJson, int? MinRating = null, ReviewStatus? ReviewStatus = null)
{
    /// <summary>Whether this is a search rather than an unfiltered status list.</summary>
    public bool HasCriteria => !string.IsNullOrEmpty(Text) || CategoryId is not null || MetadataJson is not null || MinRating is not null || ReviewStatus is not null;

    /// <summary>Top-level keys of the metadata containment filter (none without one).</summary>
    /// <returns>The keys, in document order.</returns>
    public IEnumerable<string> MetadataKeys()
    {
        if (MetadataJson is null)
        {
            return [];
        }

        using var document = System.Text.Json.JsonDocument.Parse(MetadataJson);
        return document.RootElement.EnumerateObject().Select(p => p.Name).ToList();
    }

    /// <summary>Checks bounded inputs before the database query.</summary>
    /// <returns>True when every supplied criterion is valid.</returns>
    public bool IsValid()
    {
        if (Text is { Length: > 200 } || (Text is not null && (string.IsNullOrWhiteSpace(Text) || Text.Contains('\0')))
            || CategoryId == Guid.Empty || MetadataJson is { Length: > 4096 }
            || (MinRating is { } stars && !AssetRating.IsValid(stars)))
        {
            return false;
        }

        if (MetadataJson is null)
        {
            return true;
        }

        try
        {
            AssetMetadata.Parse(MetadataJson);
            return !MetadataJson.Contains('\0');
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
