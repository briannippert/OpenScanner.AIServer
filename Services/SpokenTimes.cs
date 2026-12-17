using System.Text.RegularExpressions;

namespace OpenScanner.AIServer.Services;

/// <summary>
/// Writes a spoken clock time as H:MM. Dispatchers end a transmission with the 24-hour time
/// ("your timeout is ten forty-four"), and the recognizer writes it as "10-44", "1044" or
/// "10 44", which at 10 o'clock is the same text as a ten-code. A number becomes a time only
/// when it matches the local time of the recording (a few minutes either way) and sits where
/// dispatch says the time: at the end of the transmission or after "time"/"timeout". A ten-code
/// can match only during 10:xx or 22:xx, and then only inside that window.
/// </summary>
public static partial class SpokenTimes
{
    /// <summary>Spoken time minus recording time, in minutes. On 5,000 Salem Fire calls it was -3 to +1.</summary>
    public const int EarliestMinutes = -5, LatestMinutes = 2;

    public static string Normalize(string text, DateTime localClock, List<TranscriptCorrection> applied)
    {
        var clock = localClock.Hour * 60 + localClock.Minute;
        var times = new HashSet<string>(StringComparer.Ordinal);
        var qualified = new HashSet<int>();
        foreach (Match m in Candidate().Matches(text))
        {
            if (AsTime(m) is not { } time || !NearClock(time, clock)) continue;
            var keyword = Keyword().IsMatch(text.AsSpan(0, m.Index));
            var atEnd = Ending().IsMatch(text.AsSpan(m.Index + m.Length));
            // "223" is as often a unit number as 2:23, so a three-digit number needs the keyword.
            var bareShort = m.Groups["sep"].Length == 0 && m.Groups["h"].Length == 1;
            if (!keyword && (!atEnd || bareShort)) continue;
            times.Add(m.Value);
            qualified.Add(m.Index);
        }
        if (times.Count == 0) return text;
        // The readback repeats the time mid-transmission ("Parkland, 8-23. Available, 8-23."):
        // the same number closing a clause is the same time.
        return Candidate().Replace(text, m =>
        {
            if (!qualified.Contains(m.Index) &&
                (!times.Contains(m.Value) || !ClauseEnd().IsMatch(text.AsSpan(m.Index + m.Length)))) return m.Value;
            var time = m.Groups["h"].Value + ":" + m.Groups["m"].Value;
            if (time == m.Value) return m.Value;
            applied.Add(new(m.Value, time, "time"));
            return time;
        });
    }

    private static int? AsTime(Match m)
    {
        var h = int.Parse(m.Groups["h"].Value);
        var mm = int.Parse(m.Groups["m"].Value);
        return h <= 23 && mm <= 59 ? h * 60 + mm : null;
    }

    private static bool NearClock(int spoken, int clock)
    {
        var offset = ((spoken - clock) % 1440 + 1440 + 720) % 1440 - 720;
        return offset is >= EarliestMinutes and <= LatestMinutes;
    }

    // Not part of a longer number, a dashed digit string ("329-10-0722") or a decimal ("13.4").
    [GeneratedRegex(@"(?<![\d.:-])(?<h>\d{1,2})(?<sep>[-:]?)(?<m>\d{2})(?![\d:-]|\.\d)")]
    private static partial Regex Candidate();

    [GeneratedRegex(@"\b(?:time|timeout|timeline)\b[^.\d]{0,15}$", RegexOptions.IgnoreCase)]
    private static partial Regex Keyword();

    [GeneratedRegex(@"^[\s.,!?]*(?:over[\s.,!?]*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex Ending();

    [GeneratedRegex(@"^\s*(?:[.,!?]|$)")]
    private static partial Regex ClauseEnd();
}
