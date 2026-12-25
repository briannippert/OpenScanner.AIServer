using System.Globalization;
using System.Text.RegularExpressions;

namespace OpenScanner.AIServer.Services;

/// <summary>What a transmission says about one unit. Unit is null when it speaks of all companies on the call.</summary>
public sealed record UnitStatus(string? Unit, string Status);

/// <summary>
/// Reads unit statuses from fire and EMS radio wording by rule, without the model: "Tower 1, you're
/// available, 20:07." gives Tower 1 available. It is meant for every transmission, including the ones
/// the model calls chatter, so it returns nothing rather than guess whose status it heard.
/// </summary>
public static class UnitStatusReader
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.Compiled;
    public const string Dispatched = "dispatched", EnRoute = "en_route", OnScene = "on_scene",
        Transporting = "transporting", AtHospital = "at_hospital", Available = "available";

    private static readonly string[] Numbers = ["zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten"];
    private const string Number = @"(?<number>\d{1,2}|one|two|three|four|five|six|seven|eight|nine|ten)(?![\d:.]*\d)(?!-(?:year|month|car|story))";
    private static readonly Regex Unit = new(
        $@"\b(?<kind>engine|rescue|medic|ambulance|tower|ladder|truck|squad|car|battalion|utility|tanker|tank|forestry|paramedic|medical(?=[\s,-]*(?:1|one)\b))[\s,-]*{Number}\b", Options);

    private const string Hospitals = @"(?:the\s+)?(?:parkland|holy\s+family|family|lawrence(?:\s+general)?|general|hospital|elliot|catholic\s+medical|st\.?\s+joe\S*|southern|med(?:ical)?\s+center|exeter\s+hospital|portsmouth\s+hospital)\b";

    // In order: the first pattern that fits a stretch of text decides it.
    private static readonly (string Status, Regex Pattern)[] Statuses =
    [
        (AtHospital, new($@"\b(?:off|arrived|arriving|out)\s+(?:at|of|to)?\s*{Hospitals}", Options)),
        (Transporting, new($@"\b(?:transporting|(?:en|in)\s*-?route\s+to\s+{Hospitals})", Options)),
        (Available, new(
            @"\b(?:(?<!next\s)available(?!\s+(?:for|to)\b)|(?:back\s+)?in[\s-]service|(?:back\s+)?(?:in|and)\s+quarters|back\s+in\s+town|(?<=\d,?\s)quarters(?=\W*(?:$|engine|rescue|tower|\d))|returning|cancell?ed|" +
            @"(?<!and\s)(?<!all\s)clear(?:ed|ing)?(?!\s+(?:to|for|on|copy|cop|text|street|view|all)\b))\b", Options)),
        (OnScene, new(@"\b(?:on[\s-]scene|on\s+location|on\s+arrival|arrived)\b", Options)),
        (EnRoute, new(@"\b(?:responding|(?:en|in)\s*-?route|on\s+the\s+way)\b", Options)),
        (Dispatched, new(@"\brespond\b", Options)),
    ];

    // Everyone on the call: "all companies available", "companies in service".
    private static readonly Regex Everyone = new(@"\b(?:all\s+(?:of\s+)?(?:the\s+)?(?:fire\s+)?(?:companies|company|units)|companies)\b", Options);
    // Somebody else's status: "PD on scene", "medic available", "the manager's on the way".
    private static readonly Regex OtherSubject = new(
        @"\b(?:pd|police|officers?|troopers?|state|medics?|mags|patient|every(?:one|body)(?:\s+else)?|manager|owner|homeowner|resident|caller|key\s?holder|occupants?|family|wrecker|tow|" +
        @"car|vehicle|he|he's|she|she's|they|they're|it|it's|he'll|she'll|they'll|who|anyone|somebody|(?<!out\s(?:of|from)\s)station|units?|eversource|unitil|dpw|the\s+\w+\s+chief)\b", Options);
    // Not a report that it has happened: a question, a condition, a wish or a denial.
    private static readonly Regex NotSaid = new(
        @"\b(?:not|stay|isn't|aren't|won't|can't|if(?!\s+you're\s+responding)|when|once|until|unless|before|after|should|shortly|would|could|need|want|waiting|eta|remaining|negative|are\s+you|is\s+(?:he|she|the)|do\s+you|did\s+you)\b", Options);
    private static readonly Regex Clause = new(@"[^.?!;]+[.?!;]*", RegexOptions.Compiled);

    /// <param name="speaker">The name of the only field radio heard, when it has one ("Rescue 4").</param>
    /// <param name="towns">Other towns whose units may be heard: "Windham Engine 3" is not the channel's own Engine 3.</param>
    /// <param name="townRequired">On a channel of many towns "Engine 3" alone could be anyone's, so it is left out.</param>
    public static IReadOnlyList<UnitStatus> Read(string text, string? speaker = null,
        IReadOnlyCollection<string>? towns = null, bool townRequired = false)
    {
        text = TransmissionAnalyzer.ShortUnitNames(text);
        var town = towns is { Count: > 0 }
            ? new Regex($@"(?<![\p{{L}}\p{{N}}])({string.Join('|', towns.OrderByDescending(t => t.Length).Select(Regex.Escape))})(?:\s+fire)?[\s,]+$", RegexOptions.IgnoreCase)
            : null;
        List<(string Name, int At, int End)> Units(string said) => Find(said, town);
        // Whoever was named last is who "you're" and "we're" are about.
        List<string> about = Units(speaker ?? "").Select(u => u.Name).Take(1).ToList();
        var found = new List<UnitStatus>();
        foreach (Match clause in Clause.Matches(text))
        {
            var said = clause.Value;
            var units = Units(said);
            var question = said.EndsWith('?');
            var from = 0;
            foreach (var (status, at, end) in Reports(said))
            {
                var before = said[from..at];
                var named = units.Where(u => u.At >= from && u.At < at).ToList();
                // Only the words between the last unit and the status say whose it is.
                var between = named.Count > 0 ? said[named[^1].End..at] : before;
                from = end;
                if (named.Count > 0) about = Group(named, said);
                if (question || NotSaid.IsMatch(before)) continue;
                if (Everyone.IsMatch(between))
                {
                    if (status is Available or OnScene or EnRoute) found.Add(new(null, status));
                    continue;
                }
                if (OtherSubject.IsMatch(between)) continue;
                found.AddRange(about.Select(u => new UnitStatus(u, status)));
            }
            var rest = units.Where(u => u.At >= from).ToList();
            if (rest.Count > 0 && from == 0) about = Group(rest, said);
        }
        // The last thing said of a unit stands; a call to respond is not undone by "responding".
        if (townRequired) found.RemoveAll(s => s.Unit is not null && !towns!.Any(t => s.Unit.StartsWith(t + " ", StringComparison.OrdinalIgnoreCase)));
        return found.GroupBy(s => s.Unit).Select(g => g.Last()).ToList();
    }

    /// <summary>The units a status is about: the run of names ending with the last ("Engine 1, Rescue 4 and Medic 1").</summary>
    private static List<string> Group(List<(string Name, int At, int End)> units, string text)
    {
        var group = new List<string> { units[^1].Name };
        for (var i = units.Count - 2; i >= 0; i--)
        {
            if (!Regex.IsMatch(text[units[i].End..units[i + 1].At], @"^(?:[\s,&-]|\b(?:and|with|the|attention)\b)*$", RegexOptions.IgnoreCase)) break;
            group.Insert(0, units[i].Name);
        }
        return group.Distinct().ToList();
    }

    private static IEnumerable<(string Status, int At, int End)> Reports(string text)
    {
        var taken = new List<(string Status, int At, int End)>();
        foreach (var (status, pattern) in Statuses)
            foreach (Match m in pattern.Matches(text))
                if (!taken.Any(t => m.Index < t.End && t.At < m.Index + m.Length))
                    taken.Add((status, m.Index, m.Index + m.Length));
        return taken.OrderBy(t => t.At);
    }

    private static List<(string Name, int At, int End)> Find(string text, Regex? town) => Unit.Matches(text).Select(m =>
    {
        var number = m.Groups["number"].Value.ToLowerInvariant();
        var index = Array.IndexOf(Numbers, number);
        var kind = m.Groups["kind"].Value.ToLowerInvariant();
        if (kind is "medical" or "paramedic") kind = "medic";
        var from = town?.Match(text[..m.Index]) is { Success: true } t ? CultureInfo.InvariantCulture.TextInfo.ToTitleCase(t.Groups[1].Value.ToLowerInvariant()) + " " : "";
        return ($"{from}{char.ToUpperInvariant(kind[0])}{kind[1..]} {(index >= 0 ? index : int.Parse(number))}", m.Index, m.Index + m.Length);
    }).ToList();
}
