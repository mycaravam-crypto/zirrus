namespace Zirrus.Domain.Assets;

/// <summary>Rules for per-user asset ratings (ADR 0013).</summary>
public static class AssetRating
{
    /// <summary>Lowest number of stars.</summary>
    public const int MinStars = 1;

    /// <summary>Highest number of stars.</summary>
    public const int MaxStars = 5;

    /// <summary>True when <paramref name="stars"/> is a whole number of stars in range.</summary>
    /// <param name="stars">Candidate value.</param>
    /// <returns>Whether the value may be stored.</returns>
    public static bool IsValid(int stars) => stars is >= MinStars and <= MaxStars;

    /// <summary>Average stars for display, or null when nobody has rated.</summary>
    /// <param name="count">Number of ratings.</param>
    /// <param name="sum">Sum of their stars.</param>
    /// <returns>The average rounded to three decimals, or null.</returns>
    public static decimal? Average(int count, int sum) =>
        count <= 0 ? null : Math.Round((decimal)sum / count, 3, MidpointRounding.AwayFromZero);
}
