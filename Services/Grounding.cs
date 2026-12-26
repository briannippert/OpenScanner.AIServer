using System.Text.RegularExpressions;

namespace OpenScanner.AIServer.Services;

/// <summary>
/// Checks that generated text only states what its sources said. A heuristic, not a proof:
/// every number and every capitalized name in the text (other than a sentence's first word
/// and generic dispatch vocabulary) must appear in a source. It catches invented addresses,
/// unit numbers and names, not paraphrase errors. Mirrors eval/eval_common.py.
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

    // "No units responded", "no outcome was reported", "the status was not provided": nobody on the
    // radio says so, the model only heard no reply.
    private const string Absence =
        @"(?:no\s+(?:(?:other|further|additional|specific|responding)\s+)*(?:units?|companies|crews|officers|responders|outcome|resolution|status|details|information)\b" +
        @"(?:\s+or\s+\w+)?\s+(?:\w+\s+){0,3}?(?:responded|reported|arrived|provided|given|stated|mentioned|dispatched|specified|available)\b[^,.;]*" +
        @"|(?:the\s+)?(?:\w+\s+){0,2}(?:outcome|status|resolution)\s+(?:was|were|is)\s+(?:not\s+(?:reported|provided|given|stated|mentioned|specified)|unknown)\b[^,.;]*)";
    private const RegexOptions AbsenceOptions = RegexOptions.IgnoreCase | RegexOptions.Compiled;
    private static readonly Regex AbsenceFirst = new($@"^{Absence}(?:,?\s*(?:and|but|while|though|although)\s+|[,;]\s*)", AbsenceOptions);
    private static readonly Regex AbsenceLast = new($@"(?:[,;]?\s*\b(?:and|but|while|though|although|with)\s+|[,;]\s*){Absence}(?=[.!?]?$)", AbsenceOptions);
    private static readonly Regex AbsenceAnywhere = new($@"\b{Absence}", AbsenceOptions);
    private static readonly Regex SaidNobody = new(@"\bno\s+(?:other\s+)?(?:units?|companies|crews|officers|ambulances?)\b", AbsenceOptions);

    /// <summary>
    /// The text without claims that nobody responded or that something was not reported, unless a
    /// transmission says there are no units. What else the sentence says is kept.
    /// </summary>
    public static string WithoutAbsenceClaims(string text, IReadOnlyCollection<string?> sources)
    {
        if (!AbsenceAnywhere.IsMatch(text) || sources.Any(s => s is not null && SaidNobody.IsMatch(s))) return text;
        return string.Join(' ', Sentence.Split(text.Trim()).Select(s =>
        {
            if (!AbsenceAnywhere.IsMatch(s)) return s;
            s = AbsenceLast.Replace(AbsenceFirst.Replace(s, ""), "");
            return s.Length == 0 || AbsenceAnywhere.IsMatch(s) ? "" : char.ToUpperInvariant(s[0]) + s[1..];
        }).Where(s => s.Length > 0));
    }

    public static int SentenceCount(string text) => Sentence.Split(text.Trim()).Count(s => s.Length > 0);

    /// <summary>The sentences of <paramref name="text"/> that are grounded, in order.</summary>
    public static string KeepGroundedSentences(string text, IReadOnlyCollection<string?> sources) =>
        string.Join(' ', Sentence.Split(text.Trim()).Where(s => s.Length > 0 && Ungrounded(s, sources).Count == 0));
}
