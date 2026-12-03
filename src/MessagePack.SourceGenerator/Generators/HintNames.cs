using Microsoft.CodeAnalysis;

namespace MessagePack.SourceGenerator.Generators;

/// <summary>
/// Hint names are compared without regard to case, type names are not: App.Dto.User and App.DTO.User would add one
/// hint twice, which fails the whole generator (CS8785, a warning: the build goes on without any generated file).
/// The names that have such a twin get a hash of their exact spelling appended.
/// </summary>
internal static class HintNames
{
    const string Extension = ".g.cs";

    /// <summary>
    /// The names that differ from another one only in case. Collected once; the array is empty (and so unchanged) in
    /// every ordinary compilation, which keeps the per-type outputs that combine with it cached.
    /// </summary>
    public static IncrementalValueProvider<EquatableArray<string>> CaseTwins(IncrementalValuesProvider<string?> names) =>
        names
            .Collect()
            .Select(static (names, _) => new EquatableArray<string>([.. names
                .Where(static n => n is not null)
                .Distinct(StringComparer.Ordinal)
                .GroupBy(static n => n!, StringComparer.OrdinalIgnoreCase)
                .Where(static g => g.Count() > 1)
                .SelectMany(static g => g)
                .OrderBy(static n => n, StringComparer.Ordinal)!]));

    /// <summary>The hint name itself, or, for one of the <paramref name="twins"/>, the name with its hash.</summary>
    public static string Distinguish(string hintName, EquatableArray<string> twins) =>
        twins.AsArray().Contains(hintName, StringComparer.Ordinal) ? WithHash(hintName) : hintName;

    /// <summary>The name with the hash of its exact spelling, in front of the file extension when it carries one.</summary>
    public static string WithHash(string hintName)
    {
        var suffix = "_" + StableHash(hintName);
        return hintName.EndsWith(Extension, StringComparison.Ordinal)
            ? hintName.Insert(hintName.Length - Extension.Length, suffix)
            : hintName + suffix;
    }

    // FNV-1a over the exact spelling: stable across runs and machines (string.GetHashCode is neither)
    static string StableHash(string text)
    {
        var hash = 2166136261;
        foreach (var c in text)
        {
            hash = unchecked((hash ^ c) * 16777619);
        }
        return hash.ToString("x8", System.Globalization.CultureInfo.InvariantCulture);
    }
}
