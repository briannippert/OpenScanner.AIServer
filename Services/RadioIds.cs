using System.Text.RegularExpressions;

namespace OpenScanner.AIServer.Services;

/// <summary>
/// Keeps numeric radio IDs out of summaries. The model is only given radio names, never IDs, but
/// a client may send back summaries stored before that, and the model copies what it reads.
/// </summary>
public static class RadioIds
{
    private static readonly Regex Parenthesized = new(
        @"\s*\(\s*(?:unit\s+)?radio(?:\s+(?:unit|id))*\s*#?(?<id>\d+)\s*\)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Named = new(
        @"\b(?:(?:reporting|police|fire)\s+)?(?:unit\s+)?radio(?:\s+(?:unit|id))*\s*#?(?<id>\d+)\b(?!\.\d)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    // "Unit 864754", "Rescue 864777": a known ID used as the unit's number.
    private static readonly Regex UnitNumber = new(@"(?<=\b[A-Za-z]+)\s+#?(?<id>\d{4,})\b", RegexOptions.Compiled);

    /// <summary>
    /// <paramref name="summary"/> with radio IDs removed: "Radio 864017 reports..." becomes
    /// "Unit reports...". Numbers the call itself says (<paramref name="spoken"/>) are kept.
    /// </summary>
    public static string? Strip(string? summary, IReadOnlySet<long> ids, string spoken)
    {
        if (string.IsNullOrWhiteSpace(summary)) return summary;
        bool Said(Match m, string before) =>
            Regex.IsMatch(spoken, $@"{before}(?<!\d){m.Groups["id"].Value}(?!\d)", RegexOptions.IgnoreCase);
        var text = Parenthesized.Replace(summary, m => Said(m, @"\bradio\W+") ? m.Value : "");
        text = Named.Replace(text, m => Said(m, @"\bradio\W+") ? m.Value : StartsSentence(text, m.Index) ? "Unit" : "a unit");
        return UnitNumber.Replace(text, m =>
            long.TryParse(m.Groups["id"].Value, out var id) && ids.Contains(id) && !Said(m, "") ? "" : m.Value).Trim();
    }

    private static bool StartsSentence(string text, int index)
    {
        var before = text.AsSpan(0, index).TrimEnd();
        return before.Length == 0 || before[^1] is '.' or '!' or '?';
    }
}
