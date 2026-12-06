using System.Text.Json;
using System.Text.Json.Nodes;
using Chronicle.Plugins.Models;

namespace Chronicle.Services.ProviderRecords;

/// <summary>
/// Lays what a record group adds to an item (its <see cref="Chronicle.Plugins.ItemContribution"/>) over the metadata call's result:
/// a single value replaces, lists unite (one entry per person and role, one per image address, one per text), and the keys of
/// <c>extendedData</c> replace. The call's result is never mutated in place; the merged copy is what gets stored.
/// </summary>
public static class ContributionMerge
{
    public static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>The metadata with the contribution laid over it. Neither argument is changed.</summary>
    public static MediaMetadata Overlay(MediaMetadata baseline, MediaMetadata partial)
    {
        var merged = JsonSerializer.Deserialize<MediaMetadata>(JsonSerializer.Serialize(baseline, Options), Options) ?? new MediaMetadata();
        merged.Results = null;

        // Identity and the title are the call's own; a contribution never renames or re-keys an item.
        if (!string.IsNullOrWhiteSpace(partial.Overview)) merged.Overview = partial.Overview;
        merged.Year = partial.Year ?? merged.Year;
        merged.SourceUrl = Nz(partial.SourceUrl) ?? merged.SourceUrl;
        merged.PosterUrl = Nz(partial.PosterUrl) ?? merged.PosterUrl;
        merged.BackdropUrl = Nz(partial.BackdropUrl) ?? merged.BackdropUrl;
        merged.LogoUrl = Nz(partial.LogoUrl) ?? merged.LogoUrl;
        merged.BannerUrl = Nz(partial.BannerUrl) ?? merged.BannerUrl;
        merged.ThumbUrl = Nz(partial.ThumbUrl) ?? merged.ThumbUrl;
        merged.ClearartUrl = Nz(partial.ClearartUrl) ?? merged.ClearartUrl;
        merged.DiscUrl = Nz(partial.DiscUrl) ?? merged.DiscUrl;
        merged.CharacterArtUrl = Nz(partial.CharacterArtUrl) ?? merged.CharacterArtUrl;
        merged.RuntimeMinutes = partial.RuntimeMinutes ?? merged.RuntimeMinutes;
        merged.Rating = partial.Rating ?? merged.Rating;

        merged.Genres = Union(merged.Genres, partial.Genres, g => g.Trim().ToLowerInvariant());
        merged.Tags = Union(merged.Tags, partial.Tags, g => g.Trim().ToLowerInvariant());
        merged.AlternateNames = Union(merged.AlternateNames, partial.AlternateNames, g => g.Trim().ToLowerInvariant());
        merged.Cast = Union(merged.Cast, partial.Cast, c => $"{c.ExternalPersonId ?? c.Name.ToLowerInvariant()}|{c.Role?.ToLowerInvariant()}");
        merged.Crew = Union(merged.Crew, partial.Crew, c => $"{c.ExternalPersonId ?? c.Name.ToLowerInvariant()}|{c.Job?.ToLowerInvariant()}");
        merged.AdditionalImages = Union(merged.AdditionalImages, partial.AdditionalImages, i => i.Url);

        merged.ExtendedData = MergeExtended(merged.ExtendedData, partial.ExtendedData);
        return merged;
    }

    private static string? Nz(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;

    private static List<T> Union<T>(List<T> first, List<T> second, Func<T, string> key)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<T>(first.Count + second.Count);
        foreach (var item in first.Concat(second))
            if (seen.Add(key(item))) result.Add(item);
        return result;
    }

    private static JsonElement? MergeExtended(JsonElement? current, JsonElement? added)
    {
        if (added is not { ValueKind: JsonValueKind.Object } a) return current;
        if (current is not { ValueKind: JsonValueKind.Object } c) return a.Clone();
        var node = JsonNode.Parse(c.GetRawText())!.AsObject();
        foreach (var property in a.EnumerateObject())
            node[property.Name] = JsonNode.Parse(property.Value.GetRawText());
        using var doc = JsonDocument.Parse(node.ToJsonString());
        return doc.RootElement.Clone();
    }
}
