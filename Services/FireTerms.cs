using System.Text.RegularExpressions;

namespace OpenScanner.AIServer.Services;

/// <summary>
/// Fire radio terms that sound like an incident but are not one. "Fire alarm" is the dispatch
/// center's radio name, and a "still alarm" or "box alarm" is the size of a response (a still
/// alarm is sent for chest pain too). A small model reads all three as an activated alarm, so
/// they are rewritten before it sees the text, and an alarm or fire it reports anyway must have
/// support in what was said.
/// </summary>
internal static class FireTerms
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.Compiled;

    // Response levels: "on a still alarm", "with the box alarm". "Radio box alarm" is a real
    // alarm box and is kept. "On a fire alarm" right after a unit is "still alarm" misheard, as is
    // "with a fire alarm. Respond ...".
    private static readonly Regex ResponseLevel = new(
        @"\bstill\s+alarm\b" +
        @"|(?<=\b(?:with|on|for)\s+(?:an?|the)\s+)box\s+alarm\b(?!\s+activat)" +
        @"|(?<=\d\s*,?\s+on\s+a\s+)fire\s+alarm\b(?!\s+(?:activat|sounding|system|panel))" +
        @"|(?<=\bwith\s+a\s+)fire\s+alarm\b(?=\s*[.,]?\s*respond)", Options);

    private static readonly Regex AnAssignment = new(@"\b(a)\s+assignment\b", Options);

    // "Fire alarm" describes an alarm when followed by what it did or what part of it is meant...
    private const string Described =
        @"(?=\s+(?:activat|sounding|going\s+off|went\s+off|ringing|system|panel|control\s+panel|pull|zone|detector|" +
        @"malfunction|trouble|issue|problem|investigation|reset|showing|test|drill|tech|rep\b|company|" +
        @"(?:is|was|has\s+been|keeps)\s+(?:sounding|going|activated|ringing|reset))|\s*[,.]\s*(?:activat|sounding))";
    // ...or preceded by words nobody puts before a radio name. "Command a fire alarm" and
    // "Engine 1 a fire alarm" are "to fire alarm" misheard.
    private const string Preceded =
        @"(?<=\b(?:residential|commercial|activated|active|audible|hardwired|her|his|their|your|building|apartment|house|" +
        @"accidental|false|possible|reported|smoke\s+and|(?<!\b(?:command|commander|engine|rescue|medic|ambulance|tower|ladder)\s+(?:\d+\s+)?)an?)\s+)";
    private static readonly Regex DispatchName = new(
        $@"(?!\bfire\s+alarms?\b{Described})(?!{Preceded}fire\s+alarm)\bfire\s+alarm\b", Options);

    /// <summary>Rewrites the dispatch center's name to "Dispatch" and response levels to "assignment", and joins ages read digit by digit.</summary>
    internal static string Normalize(string text) =>
        DispatchName.Replace(AnAssignment.Replace(ResponseLevel.Replace(SpokenAges.Join(text), "assignment"), "$1n assignment"), "Dispatch");

    private static readonly Regex OnlyNames = new(@"^(?:\W|\b(?:fire|alarm|dispatch|answering)\b)*$", Options);

    /// <summary>
    /// True when nothing but the words "fire" and "fire alarm" was said: a hail, or the speech
    /// model repeating itself on noise ("Fire. Fire. Fire."). There is no incident in it.
    /// </summary>
    internal static bool OnlyHail(string text) => OnlyNames.IsMatch(Normalize(text));

    private static readonly Regex AlarmEvidence = new(
        @"\b(?:alarms?|activat\w*|activation|detectors?|smokes?|smoking|panel|pull(?:ed)?\s+station|reset\w*|silenc\w*|zones?|" +
        @"sounding|audibles?|strobes?|sprinkler|evacuat\w*|box(?:es)?|carbon\s+monoxide|co|burnt|cooking|odou?r|keypad|keyholder|key\s+holder)\b",
        Options);

    // "Fire" inside a name ("Rye Fire", "Fire Department", "Fire Zone 2") is no evidence, so the
    // word counts only in wording that describes one.
    private static readonly Regex FireEvidence = new(
        @"\b(?:on|caught|catching|a|the|this|that|any|no|your|active|working|possible|reported|small|large|big|structure|building|house|" +
        @"apartment|garage|shed|brush|woods|grass|mulch|car|vehicle|automobile|truck|trailer|axle|engine|chimney|kitchen|stove|oven|dryer|" +
        @"electrical|electric|transformer|pole|wire|wires|tree|trash|dumpster|rubbish|roof|wall|attic|basement|boiler|furnace|outside|" +
        @"illegal|camp)\s+fires?\b(?!\s+(?:alarm|department|dept|engine|station|chief|marshal|zone|truck|company|companies|hydrant|panel|" +
        @"channel|frequency|academy|prevention|inspection|watch|house)\b)" +
        @"|\bfires?\s+(?:in|at|out|showing|through|is|was|knocked|under|spreading|extending|extension|extinguish\w*|attack|on\s+(?:the|a|arrival))\b" +
        @"|\bfires?,?\s+on\s+\d+,?\s+(?:\w+\s+){1,3}(?:road|street|avenue|ave|drive|lane|court|circle|way)\b" +
        @"|\b(?:smoke|smoking|smok(?:e|ey)|flames?|burn(?:s|ing|ed|t)?|smou?lder\w*|spark(?:s|ing)?|arcing|rekindl\w*|extinguish\w*|" +
        @"hand\s?lines?|hydrants?|overhaul\w*|explosion|exploded|fully\s+involved|heavy\s+involvement)\b", Options);

    /// <summary>Whether the call itself says something that supports the category; other categories need none.</summary>
    internal static bool Supports(string? callType, string text) => callType switch
    {
        "alarm" => AlarmEvidence.IsMatch(Normalize(text)),
        "fire" => FireEvidence.IsMatch(Normalize(text)),
        _ => true
    };
}
