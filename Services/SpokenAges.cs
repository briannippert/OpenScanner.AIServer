using System.Text.RegularExpressions;

namespace OpenScanner.AIServer.Services;

/// <summary>Ages read out digit by digit: "6-5-year-old" is 65, and so is "65, that's 6-5-year-old".</summary>
internal static class SpokenAges
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.Compiled;
    private static readonly Regex Repeated = new(
        @"\b(\d)(\d)\b[\s,.-]*(?:(?:that's|that\s+is|it's)[\s,]+)?\1-\2(?=[\s-]+years?\b)", Options);
    private static readonly Regex Split = new(@"(?<![\d-])([1-9])-(\d)(?=[\s-]+years?[\s-]+old\b)", Options);

    internal static string Join(string text) => Split.Replace(Repeated.Replace(text, "$1$2"), m =>
        // On its own, "6-7 year old" may be a child of six or seven.
        m.Groups[2].Value[0] - m.Groups[1].Value[0] == 1 ? m.Value : m.Groups[1].Value + m.Groups[2].Value);
}
