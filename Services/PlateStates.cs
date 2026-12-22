using System.Text.RegularExpressions;

namespace OpenScanner.AIServer.Services;

/// <summary>
/// Tells the town and state a call names as a location from those of a license plate. "28 Hillcrest,
/// New Jersey, Robert, 69, Robert, Sam, Frank" is a stop at 28 Hillcrest in the channel's own town: the
/// state belongs to the plate. The prompt says so too, but the model does not always follow it.
/// </summary>
public static class PlateStates
{
    // Police and NATO alphabets with their common variants. "Boston" is said for B around here, and
    // a lone "a" or "I" is a word.
    private const string Letters =
        "adam|alpha|alfa|boy|bravo|boston|baker|charles|charlie|david|delta|edward|echo|eddie|frank|foxtrot|george|golf|henry|hotel|" +
        "ida|india|john|juliet|king|kilo|lincoln|lima|mary|mike|michael|nora|nancy|november|ocean|oscar|paul|peter|papa|" +
        "queen|quebec|robert|romeo|sam|sierra|tom|tango|thomas|union|uniform|victor|william|whiskey|x-?\\s?ray|young|yankee|zebra|zulu|[b-hj-z]";

    // Longest first, so "West Virginia" is not read as "Virginia". Abbreviations only in capitals:
    // "in", "or" and "me" are words.
    private static readonly string States = string.Join('|', Geo.StateAliases.OrderByDescending(s => s.Length)
        .Select(s => s.Length == 2 ? Regex.Escape(s) : $"(?i:{Regex.Escape(s)})"));

    private static readonly Regex Plate = new(
        $@"\b(?:{States})\b[\s,.]+(?<plate>(?i:(?:\d+|{Letters})\b(?:[\s,.-]+(?:\d+|{Letters})\b)*))", RegexOptions.Compiled);
    private static readonly Regex Part = new($@"(?<digits>\d+)|(?<letter>\b(?:{Letters})\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex StateName = new($@"\b(?<state>{States})\b(?!\s+(?<next>\p{{L}}+))|\b(?<state>{States})\b\s+(?<next>\p{{L}}+)",
        RegexOptions.Compiled);

    /// <summary>The text without its plates and the states read out with them.</summary>
    internal static string WithoutPlates(string text) => Plate.Replace(text, m => IsPlate(m.Groups["plate"].Value) ? " ; " : m.Value);

    /// <summary>"Mass, 2 vehicles", "Mass, 45-year-old" and "NH 03079" are not plates.</summary>
    private static bool IsPlate(string value)
    {
        var parts = Part.Matches(value);
        var digits = parts.Where(p => p.Groups["digits"].Success).Sum(p => p.Length);
        var letters = parts.Count(p => p.Groups["letter"].Success);
        return letters > 0 ? digits + letters >= 3 : digits >= 6;
    }

    /// <summary>
    /// Clears a city or state that the call does not give as its location, and removes them from the
    /// address, so that the channel's own are used. A state that only the model supplied is kept with
    /// a city the call names ("Methuen" is in MA).
    /// </summary>
    internal static void KeepSpokenLocality(Dictionary<string, string?> fields, string text, string defaultCity, string defaultState)
    {
        var spoken = WithoutPlates(text);
        var city = fields["city"];
        if (!string.IsNullOrWhiteSpace(city) && !Geo.Same(city, defaultCity) && !Names(spoken, city)) fields["city"] = null;
        var state = fields["state"];
        // The model sometimes gives a town as the state: "in Temple at 149 Colburn Road".
        if (!string.IsNullOrWhiteSpace(state) && string.IsNullOrWhiteSpace(fields["city"]) && !StateName.IsMatch(state) && Names(spoken, state))
            fields["city"] = state;
        if (!string.IsNullOrWhiteSpace(state) && !KeepState(state)) fields["state"] = null;

        if (string.IsNullOrWhiteSpace(fields["address"])) return;
        var parts = fields["address"]!.Split(',').Select(p => p.Trim()).ToArray();
        var dropped = false;
        var kept = parts.Take(1).Concat(parts.Skip(1).Where(part =>
        {
            var name = Regex.Replace(part, @"\s*\b\d{5}(?:-\d{4})?$", "");
            var remove = name.Length == 0 ? dropped
                : Geo.IsState(name) ? !KeepState(name)
                : fields["city"] is null && Geo.Same(name, city);
            dropped |= remove;
            return !remove;
        })).ToArray();
        if (!dropped) return;
        fields["address"] = string.Join(", ", kept);
        fields["postalCode"] = null;

        bool KeepState(string value) => Geo.IsState(value) && (Geo.SameState(value, defaultState) || NamesState(spoken, value) ||
            !string.IsNullOrWhiteSpace(fields["city"]) && !Geo.Same(fields["city"], defaultCity) && !NamesState(text, value));
    }

    // "South Hampton" and "Southampton" are the same words to the speech model.
    private static bool Names(string text, string name) => Letter(text).Contains(Letter(name), StringComparison.Ordinal);
    private static string Letter(string value) => string.Concat(value.ToLowerInvariant().Where(char.IsLetterOrDigit));

    /// <summary>"Massachusetts Avenue" is a street.</summary>
    private static bool NamesState(string text, string state) => StateName.Matches(text).Any(m =>
        Geo.SameState(m.Groups["state"].Value, state) && !StreetGeocoder.IsRoadType(m.Groups["next"].Value));
}
