using System.Text.RegularExpressions;

namespace OpenScanner.AIServer.Services;

/// <summary>
/// Radio traffic recognizable without the model: hails and acknowledgments, which are chatter,
/// and hospital runs, which are medical.
/// </summary>
internal static class RoutineTraffic
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.Compiled;

    // Every word must be a unit, a number or an acknowledgment. "Responding", "on scene" and "clear"
    // are not here: they are status updates. Only ten-codes that mean go ahead, copy, stand by or
    // repeat count, not ones such as 10-23 (arrived). A number of four or more digits may be a plate.
    private static readonly Regex Acknowledgments = new(
        @"^(?:[\s,.?!;:-]|\b(?:10-[23459]|(?!10-\d)\d{1,3}(?:-\d{1,2})?(?!\d)|one|two|three|four|five|six|seven|eight|nine|ten|[a-e]-?\d{1,2}|" +
        @"dispatch|headquarters|command|engine|rescue|medic|ambulance|tower|ladder|tank|tanker|truck|squad|car|battalion|chief|" +
        @"utility|unit|station|als|from|to|the|and|i'm|you're|calling|answering|answer|go\s+ahead|go|copy|copies|received?|roger|okay|ok|" +
        @"yes|yeah|affirmative|thank\s+you|thanks|stand\s?by|radio\s+check|loud\s+and\s+clear|good\s+(?:morning|evening|night)|bye)\b)+$",
        Options);

    // Read-back digits (a plate, "5-5-5-8") and a spoken mileage ("10.9") carry information.
    private static readonly Regex ReadBack = new(@"\d(?:-\d+){3}|\d\.\d", Options);

    /// <summary>True when the call only raises a unit or acknowledges one ("Rescue 1, Fire Alarm. Go ahead.").</summary>
    internal static bool OnlyAcknowledges(string text) =>
        !ReadBack.IsMatch(text) && Acknowledgments.IsMatch(FireTerms.Normalize(text));

    private static readonly Regex Hospital = new(
        @"\btransport(?:ing|ed)?\s+(?:one|two|three|\d|a\s+patient|the\s+patient)\b" +
        @"|\bwith\s+(?:one|two|1|2)\s+to\b" +
        @"|\b(?:at|to|off|from|of)\s+(?:the\s+)?(?:hospital|medical\s+center|med\s+center|emergency\s+room|er)\b" +
        @"|\b(?:ending|starting|beginning|start|any)\s+(?:mile|mileage|miles)\b" +
        @"|\boff\s+(?:at|of|to)\s+(?:the\s+)?(?:\w+\W+){1,3}(?:ending\s+)?\d{1,2}\.\d\b" +
        @"|\bpackaging\s+(?:one|two|1|2|for)\b|\bpatient\s+refusal\b", Options);

    /// <summary>True when an ambulance reports taking a patient to a hospital, arriving there, or a refusal.</summary>
    internal static bool HospitalRun(string text) => Hospital.IsMatch(text);

    // What units say about themselves, and the small words around it.
    private static readonly HashSet<string> StatusWords = new((
        "scene responding response respond route enroute clear clearing cleared available service quarters returning return tracking track " +
        "check checks show start starting going with that this from here have over back copy received receive answering answer calling " +
        "thank thanks good morning evening night please okay yeah stand ready time your you're they're last first name next unit engine rescue " +
        "medic ambulance paramedic paramedics headquarters dispatch control command center county message ahead right will").Split(' '), StringComparer.Ordinal);
    private static readonly Regex LowercaseWord = new(@"(?<![\w'])[a-z][a-z']{3,}", RegexOptions.Compiled);
    private static readonly Regex OpeningWord = new(@"(?:^|[.?!]\s+)(?<word>[A-Z][a-z']{3,})(?=\s+[a-z])", RegexOptions.Compiled);
    private static readonly Regex RecordsCheck = new(
        @"\bactive\s+and\s+(?:negative|valid)\b|\b(?:is|he's|she's|license\s+is|comes?\s+back)\s+(?:active|valid)\b|\bexpires\b|" +
        @"\bvalid\s+(?:license|operator)\b|\b(?:first|last)\s+name\b|\b(?:first|last)\s+of\s+[A-Z]|\bdate\s+of\s+birth\b|\bnegative\s+(?:2[39]|91)\b", Options);
    // Anything that sounds like an event keeps the call.
    private static readonly Regex Event = new(
        @"\b(?:weapon|gun|knife|warrant|suspen|revoked|wanted|stolen|missing|injur|accident|crash|fires?\b|smoke|alarm|activat|detector|" +
        @"assault|fight|suicid|threat|trespass|domestic|arrest|custody|stop\b|caller|complain|overdose|unconscious|conscious|breath|" +
        @"seiz|surgery|pain|blood|bleed|fall|fell|sick|patient|male\b|female\b|child|emergency|problem|behavior|psych|gas\b|odou?r|" +
        @"code\b|working|trapped|rescued?\s+from|help|refusal|transport|hospital|" +
        @"trees?\b|wires?\b|wound|animal|flood|water|elevator|911\b)", Options);
    // A street or a crossing: the call says where something is, even when no place could be read from it.
    private static readonly Regex Somewhere = new(
        @"\b(?:street|st|road|rd|avenue|ave|drive|lane|court|circle|boulevard|terrace|highway|floor|apartment)\b|\b[A-Z][a-z]+\s+at\s+[A-Z][a-z]+",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// True for traffic about nothing in particular: names, numbers and unit status with no other word
    /// ("Rockingham, Danville, 142."), and on a police channel a license or name read out. Only for a
    /// call that has no place, no type and no link to another.
    /// </summary>
    internal static bool SaysNothing(string text, string? service)
    {
        if (Event.IsMatch(text)) return false;
        if (service == "police" && RecordsCheck.IsMatch(text)) return true;
        return !Somewhere.IsMatch(text) && LowercaseWord.Matches(text).All(m => StatusWords.Contains(m.Value)) &&
            OpeningWord.Matches(text).Select(m => m.Groups["word"].Value.ToLowerInvariant()).All(w => StatusWords.Contains(w) || !SharedWords.IsCommon(w));
    }
}
