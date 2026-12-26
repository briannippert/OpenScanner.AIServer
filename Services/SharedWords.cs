using System.Text.RegularExpressions;

namespace OpenScanner.AIServer.Services;

/// <summary>
/// Tells whether two calls are about the same thing by the uncommon words they share: "swerving",
/// or "blood pressure". Which words are common comes from RadioWordList.txt.
/// </summary>
internal static class SharedWords
{
    private static readonly Regex Word = new(@"[a-z][a-z']{4,}", RegexOptions.Compiled);
    private static readonly HashSet<string> Everyday = [], Familiar = [];

    static SharedWords()
    {
        using var reader = new StreamReader(typeof(SharedWords).Assembly.GetManifestResourceStream("RadioWordList.txt")!);
        var into = Everyday;
        while (reader.ReadLine() is { } line)
        {
            if (line.StartsWith('#')) continue;
            if (line == "[familiar]") into = Familiar;
            else if (!line.StartsWith('[')) into.UnionWith(line.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        }
    }

    /// <summary>The word without its usual endings, so "swerving" and "swerved" are one.</summary>
    internal static string Stem(string word)
    {
        word = word.Replace("'s", "").Replace("'", "");
        foreach (var ending in new[] { "ing", "ed", "es", "s" })
            if (word.EndsWith(ending, StringComparison.Ordinal) && word.Length - ending.Length >= 4) return word[..^ending.Length];
        return word;
    }

    /// <summary>Whether the word is heard often enough to be listed.</summary>
    internal static bool IsCommon(string word) => Stem(word) is var stem && (Everyday.Contains(stem) || Familiar.Contains(stem));

    /// <summary>The words of five letters or more that are not heard in call after call.</summary>
    private static HashSet<string> Uncommon(string text) =>
        Word.Matches(text.ToLowerInvariant()).Select(m => Stem(m.Value)).Where(w => !Everyday.Contains(w)).ToHashSet();

    /// <summary>Whether the calls share two uncommon words, or one that is rarely heard at all.</summary>
    public static bool SameTopic(string a, string b, IEnumerable<string> areaNames)
    {
        var shared = Uncommon(a);
        shared.IntersectWith(Uncommon(b));
        shared.ExceptWith(areaNames.Select(Stem));
        return shared.Count >= 2 || shared.Any(w => !Familiar.Contains(w));
    }
}
