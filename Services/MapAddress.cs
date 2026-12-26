using System.Globalization;
using System.Text.RegularExpressions;
using OpenScanner.AIServer.Api;

namespace OpenScanner.AIServer.Services;

/// <summary>
/// The address the map found for an incident, which spells its street right when the transcript
/// did not ("29 Hadley Road" is 29 Hawley Rd).
/// </summary>
internal sealed record MapAddress(string Text, string House, string Street)
{
    private static readonly Regex Numbered = new(@"^(?<house>\d+)\s+(?<street>\S.*)$", RegexOptions.Compiled);
    // A headline that ends in streets without a number: "Fall at Brady Ave and Green Acre Drive".
    private const string Road = @"(?:[A-Z][\w']*\s+){1,3}(?:Street|St|Road|Rd|Avenue|Ave|Drive|Dr|Lane|Ln|Court|Ct|Circle|Way|Boulevard|Blvd|Place|Terrace)";
    private static readonly Regex OnlyRoads = new($@"\s(?:at|on|near)\s+(?<roads>{Road}(?:\s+(?:and|&)\s+{Road})*)\.?$", RegexOptions.Compiled);

    /// <summary>The house address most of the incident's calls were located at, the earliest on a tie; null for none.</summary>
    public static MapAddress? Of(IReadOnlyList<IncidentCall> calls) =>
        calls.Select(c => LocationDefaults.Normalize(c.MatchedAddress)?.Split(',')[0].Trim()).OfType<string>()
            .GroupBy(a => a, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count())
            .Select(g => Numbered.Match(g.Key)).Where(m => m.Success)
            .Select(m => new MapAddress(Spell(m.Value), m.Groups["house"].Value, StreetOf(m.Groups["street"].Value)))
            .FirstOrDefault(a => a.Street.Length > 0);

    // "66 N Lowell Rd" and "66 North Lowell Road" are spelled the same.
    private static string StreetOf(string street) => TransmissionAnalyzer.StreetName(Regex.Replace(street, @"\b[NSEW]\.?\s+", "", RegexOptions.IgnoreCase));

    // The street data is in capitals.
    private static string Spell(string address) => address.Any(char.IsLower) ? address
        : CultureInfo.InvariantCulture.TextInfo.ToTitleCase(address.ToLowerInvariant());

    /// <summary>Corrects a misheard street with this house number.</summary>
    public string Correct(string text) => TransmissionAnalyzer.HouseAddress.Replace(text, m =>
    {
        var said = StreetOf(m.Groups["street"].Value);
        return m.Groups["house"].Value == House && said != Street && TransmissionAnalyzer.SoundsAlike(said, Street) ? Text : m.Value;
    });

    /// <summary>The same for a headline, which also gets this address in place of the cross streets.</summary>
    public string CorrectHeadline(string headline)
    {
        headline = Correct(headline);
        if (headline.Contains(House, StringComparison.Ordinal) || OnlyRoads.Match(headline) is not { Success: true } roads ||
            StreetOf(roads.Groups["roads"].Value).Contains(Street, StringComparison.Ordinal)) return headline;
        return $"{headline[..roads.Index]} at {Text}";
    }
}
