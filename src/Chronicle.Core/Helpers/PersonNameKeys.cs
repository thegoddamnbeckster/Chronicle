using System.Text.RegularExpressions;

namespace Chronicle.Core.Helpers;

/// <summary>
/// The wide net used to find everyone a credit might be: each key is one way of writing a person's name. Two names sharing any
/// key makes them <em>candidates</em> for being one person, which is only ever a reason not to create a new person; a key by
/// itself never links anything (see PersonResolutionService).
/// </summary>
public static class PersonNameKeys
{
    private static readonly HashSet<string> Suffixes = new(StringComparer.Ordinal) { "jr", "sr", "ii", "iii", "iv", "v" };
    private static readonly Regex Separators = new(@"[.,]", RegexOptions.Compiled);

    public static IReadOnlyCollection<string> For(string? name)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(name)) return keys;

        void Add(string value)
        {
            var key = MediaItemNormalizer.NormalizeNameLoose(value);
            if (key.Length > 0) keys.Add(key);
        }

        Add(name);

        // "Name (2)" and the like: a provider's own way of telling namesakes apart.
        var bare = MediaItemNormalizer.StripTrailingParenthetical(name);
        if (bare.Length == 0) return keys;
        Add(bare);

        // Initials written with full stops are separate words here ("S.A." is two initials), and so is "Last, First".
        var words = MediaItemNormalizer.NormalizeName(Separators.Replace(bare, " "))
            .Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (words.Count >= 3 && Suffixes.Contains(words[^1])) words.RemoveAt(words.Count - 1);
        if (words.Count == 0) return keys;
        Add(string.Join(' ', words));

        // Middle names and initials removed.
        if (words.Count >= 3) words = [words[0], words[^1]];
        Add(string.Join(' ', words));

        // Two-part names reversed.
        if (words.Count == 2) Add($"{words[1]} {words[0]}");
        return keys;
    }
}
