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
}
