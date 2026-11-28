using System.Text.RegularExpressions;

namespace OpenScanner.AIServer.Services;

/// <summary>
/// Checks that generated text only states what its sources said. A heuristic, not a proof:
/// every number and every capitalized name in the text (other than a sentence's first word
/// and generic dispatch vocabulary) must appear in a source. It catches invented addresses,
/// unit numbers and names, not paraphrase errors. Mirrors scripts/eval_common.py.
/// </summary>
public static class Grounding
{
    private static readonly HashSet<string> Generic = new(StringComparer.OrdinalIgnoreCase)
    {
        "dispatch", "dispatcher", "patient", "traffic", "stop", "unit", "units", "caller", "incident", "call",
        "update", "report", "reports", "alarm", "fire", "medical", "police", "companies", "command", "crews",
        "responders", "officers", "officer", "firefighters", "units'"
    };
    private static readonly Regex SentenceStart = new(@"(?:^|[.!?;:]\s+)([A-Z][a-z]+)", RegexOptions.Compiled);
    private static readonly Regex Number = new(@"\d+", RegexOptions.Compiled);
    private static readonly Regex Name = new(@"\b[A-Z][A-Za-z]+\b", RegexOptions.Compiled);
    private static readonly Regex Sentence = new(@"(?<=[.!?])\s+(?=[A-Z0-9])", RegexOptions.Compiled);

    // Outcome claims a small model adds on its own ("the child was safe", "resolved"). A word with
    // one of these stems must have the same stem in a source.
    private static readonly string[] OutcomeStems =
        ["resolv", "stabiliz", "stable", "safe", "false", "injur", "transport", "extinguish", "deceas", "arrest",
         "evacuat", "rescued", "unharmed", "minor", "further action", "fatal", "hospitali",
         // Filler a summary uses in place of a stated outcome: "The incident was cleared."
         "clear", "confirm", "complet"];

    /// <summary>The numbers, names and outcome claims in <paramref name="text"/> that no source supports.</summary>
    public static IReadOnlyList<string> Ungrounded(string? text, IEnumerable<string?> sources)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        var haystack = string.Join(' ', sources.Where(s => !string.IsNullOrWhiteSpace(s))).ToLowerInvariant();
        var starts = SentenceStart.Matches(text).Select(m => m.Groups[1].Value).ToHashSet();
        var missing = new SortedSet<string>(StringComparer.Ordinal);
        foreach (Match m in Number.Matches(text))
            if (!Regex.IsMatch(haystack, $@"(?<!\d){m.Value}(?!\d)")) missing.Add(m.Value);
        foreach (Match m in Name.Matches(text))
        {
            if (starts.Contains(m.Value) || Generic.Contains(m.Value)) continue;
            if (!Regex.IsMatch(haystack, $@"\b{Regex.Escape(m.Value.ToLowerInvariant())}\b")) missing.Add(m.Value);
        }
        var lower = text.ToLowerInvariant();
        foreach (var stem in OutcomeStems)
            if (Regex.IsMatch(lower, $@"\b{Regex.Escape(stem)}") && !Regex.IsMatch(haystack, $@"\b{Regex.Escape(stem)}"))
                missing.Add(stem);
        return missing.ToList();
    }

    /// <summary>
    /// True when <paramref name="text"/> repeats five consecutive words of <paramref name="instructions"/>
    /// that the sources do not also contain: the model echoed its instructions instead of answering.
    /// </summary>
    public static bool EchoesInstructions(string? text, string instructions, IEnumerable<string?> sources)
    {
        static string[] Words(string? s) => Regex.Matches((s ?? "").ToLowerInvariant(), @"[a-z0-9]+").Select(m => m.Value).ToArray();
        static IEnumerable<string> Grams(string[] w) => Enumerable.Range(0, Math.Max(0, w.Length - 4)).Select(i => string.Join(' ', w[i..(i + 5)]));
        var told = Grams(Words(instructions)).ToHashSet();
        var heard = Grams(Words(string.Join(' ', sources))).ToHashSet();
        return Grams(Words(text)).Any(g => told.Contains(g) && !heard.Contains(g));
    }

    public static int SentenceCount(string text) => Sentence.Split(text.Trim()).Count(s => s.Length > 0);

    /// <summary>The sentences of <paramref name="text"/> that are grounded, in order.</summary>
    public static string KeepGroundedSentences(string text, IReadOnlyCollection<string?> sources) =>
        string.Join(' ', Sentence.Split(text.Trim()).Where(s => s.Length > 0 && Ungrounded(s, sources).Count == 0));
}
