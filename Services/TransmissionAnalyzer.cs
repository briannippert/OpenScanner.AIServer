using System.Text.RegularExpressions;
using OpenScanner.AIServer.Api;

namespace OpenScanner.AIServer.Services;

public sealed class TransmissionAnalyzer(AddressExtractor extractor, LocationEnricher locations)
{
    public async Task<TransmissionResponse?> AnalyzeAsync(string text, string? service,
        string? defaultCity, string? defaultState, CancellationToken ct)
    {
        var fields = await extractor.ExtractTransmissionAsync(text, service, ct);
        if (fields is null) return null;
        var location = await locations.EnrichAsync(fields, text, ct, defaultCity, defaultState);
        return new TransmissionResponse(fields["callType"]!, fields["service"], fields["summary"]!,
            fields["incidentStatus"], location);
    }

    private static readonly string[] LocationFields =
        ["placeName", "address", "houseNumber", "street", "unit", "city", "state", "postalCode", "country", "crossStreet"];
    // The parts of a location that must be spoken in the call it is attributed to.
    private static readonly string[] SpokenFields = ["placeName", "houseNumber", "street", "crossStreet"];

    /// <summary>
    /// /v2/transmission: analyzes <paramref name="current"/> with earlier calls as context.
    /// <paramref name="history"/> must already be validated and ordered (see
    /// <see cref="TransmissionV2Validation"/>). A location inherited from history is geocoded
    /// and checked against that history call's own text.
    /// </summary>
    public async Task<TransmissionV2Response?> AnalyzeWithContextAsync(TransmissionCall current,
        IReadOnlyList<HistoryCall> history, string? service, string? defaultCity, string? defaultState,
        CancellationToken ct)
    {
        var extraction = await extractor.ExtractTransmissionWithContextAsync(current, history, service, ct);
        if (extraction is null) return null;
        var currentText = current.Text!;
        // On a busy channel the model links calls by topic alone ("Cell 213." to a traffic stop
        // ten minutes earlier) and then describes the earlier call. A link is kept only with
        // evidence both calls share; otherwise the call is analyzed alone, as /transmission does.
        if (extraction.RelatedCallIndex is { } claimedIndex &&
            !LinkSupported(current, history[claimedIndex], history, extraction.Fields))
        {
            var alone = await extractor.ExtractTransmissionAsync(currentText, service, ct);
            if (alone is null) return null;
            extraction = new AddressExtractor.ContextExtraction(alone, null, AddressExtractor.TransmissionSource);
        }
        var fields = extraction.Fields;
        // A linked follow-up the model could only call "other" continues the related incident.
        if (fields["callType"] == "other" && extraction.RelatedCallIndex is { } linked &&
            LocationDefaults.Normalize(history[linked].CallType) is { } earlier &&
            AddressExtractor.AllowedCallTypes(fields["service"]).Contains(earlier) && earlier != "other")
            fields["callType"] = earlier;
        var relatedText = extraction.RelatedCallIndex is { } index ? history[index].Text! : null;
        var source = AttributeLocation(fields, extraction.LocationSource, currentText, relatedText);
        if (source is null)
            foreach (var field in LocationFields) fields[field] = null;
        // A linked follow-up with no spoken location: the model often links correctly but does
        // not copy the address, so extract it from the related call's own text instead.
        if (source is null && relatedText is not null)
        {
            var inherited = await extractor.ExtractAsync(relatedText, ct);
            // Credited to the current call when it repeats the same location.
            if (AttributeLocation(inherited, AddressExtractor.HistorySource, currentText, relatedText) is { } found)
            {
                foreach (var field in LocationFields) fields[field] = inherited[field];
                source = found;
            }
        }
        var location = await locations.EnrichAsync(fields,
            source == AddressExtractor.HistorySource ? relatedText! : currentText, ct, defaultCity, defaultState);
        return new TransmissionV2Response(fields["callType"]!, fields["service"], fields["summary"]!,
            fields["incidentStatus"], location,
            extraction.RelatedCallIndex is { } i ? LocationDefaults.Normalize(history[i].Id) : null, source);
    }

    // Ten-codes ("10-4", "10-1") are status words shared by every call, not identities.
    private static readonly Regex TenCode = new(@"\b10\s*-\s*\d{1,3}\b", RegexOptions.Compiled);
    // Unit and house numbers, including spoken digit groups ("1-6-3" is unit 163).
    private static readonly Regex NumberGroup = new(@"(?<![\d-])\d+(?:\s*-\s*\d+)*(?![\d-])", RegexOptions.Compiled);
    private static readonly Regex Apparatus = new(
        @"\b(engine|rescue|medic|ambulance|tower|ladder|truck|squad|car|battalion|chief|utility|tanker|forestry)\s*(\d+)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Unit identities and numbers a call names: "engine1", "163", "16".</summary>
    internal static HashSet<string> Identities(string? text)
    {
        var found = new HashSet<string>();
        if (string.IsNullOrWhiteSpace(text)) return found;
        foreach (Match m in Apparatus.Matches(text)) found.Add(m.Groups[1].Value.ToLowerInvariant() + m.Groups[2].Value);
        foreach (Match m in NumberGroup.Matches(TenCode.Replace(text, " ")))
        {
            var digits = Regex.Replace(m.Value, @"\D", "");
            // One digit is too common to identify anything; long runs are plates or phone numbers.
            if (digits.Length is >= 2 and <= 4) found.Add(digits.TrimStart('0'));
        }
        return found;
    }

    private static readonly Regex ProperName = new(@"(?<![.!?]\s|^)\b[A-Z][\w']*[a-z][\w']*\b", RegexOptions.Compiled);
    private static readonly HashSet<string> RadioWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "copy", "received", "okay", "ok", "go", "ahead", "dispatch", "fire", "alarm", "command", "engine", "rescue",
        "medic", "ambulance", "tower", "ladder", "truck", "squad", "car", "battalion", "chief", "unit", "units",
        "channel", "tac", "affirmative", "negative", "roger", "thank", "thanks", "you", "i", "i'm", "we", "the"
    };
    // Fire-ground progress reports that belong to the incident just dispatched. Bare "clear" is
    // left out: police units clear from every call.
    private static readonly Regex Progress = new(
        @"\b(on scene|on location|on arrival|nothing showing|nothing found|under control|investigating|en route|responding|" +
        @"transporting|reset|command terminated|extinguished|arrived)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Capitalized names in a call ("Dick's", "Lancelot"), without radio vocabulary.</summary>
    internal static HashSet<string> Names(string? text) =>
        string.IsNullOrWhiteSpace(text) ? [] : ProperName.Matches(text).Select(m => m.Value.ToLowerInvariant())
            .Where(w => !RadioWords.Contains(w)).ToHashSet();

    /// <summary>
    /// Whether the current call shares evidence with the call the model linked it to: a unit
    /// name or number both calls say, the extracted street or place spoken in both, a name both
    /// calls say that is not heard across most of the channel, the same field radio speaking
    /// again (a radio heard in most of the history is a dispatch console), or a fire-ground
    /// progress report on the most recent substantive call.
    /// </summary>
    internal static bool LinkSupported(TransmissionCall current, HistoryCall related, IReadOnlyList<HistoryCall> history,
        Dictionary<string, string?> fields)
    {
        string Both(string? text, string? alias) => $"{text} {alias}";
        var mine = Identities(Both(current.Text, current.SourceAlias));
        if (mine.Overlaps(Identities(Both(related.Text, related.SourceAlias)))) return true;
        foreach (var name in new[] { fields["street"], fields["placeName"] })
            if (!string.IsNullOrWhiteSpace(name) && LocationEnricher.Mentioned(name, current.Text!) &&
                LocationEnricher.Mentioned(name, related.Text!))
                return true;
        // A name shared by both calls, unless it is everywhere on the channel ("Salem").
        var shared = Names(current.Text);
        shared.IntersectWith(Names(related.Text));
        if (shared.Any(name => history.Count(h => Names(h.Text).Contains(name)) * 2 <= history.Count)) return true;
        if (Progress.IsMatch(current.Text!) && ReferenceEquals(related,
                history.LastOrDefault(h => LocationDefaults.Normalize(h.CallType) is not null)))
            return true;
        if (current.SourceId is { } radio && radio == related.SourceId &&
            !string.Equals(LocationDefaults.Normalize(current.SourceAlias), "dispatch", StringComparison.OrdinalIgnoreCase))
        {
            var heard = history.Count(h => h.SourceId == radio);
            if (heard * 2 <= history.Count) return true;
        }
        return false;
    }

    /// <summary>
    /// Decides which call the extracted location was spoken in: the current call, the related
    /// history call, or neither (null, and the location is dropped). The model's label is only
    /// accepted when the spoken parts of the location actually appear in that call's text, so a
    /// location copied from an unrelated call, or invented, never produces a pin.
    /// </summary>
    internal static string? AttributeLocation(Dictionary<string, string?> fields, string? claimed,
        string currentText, string? relatedText)
    {
        var spoken = SpokenFields.Select(f => fields[f]).Where(v => !string.IsNullOrWhiteSpace(v)).ToList();
        if (spoken.Count == 0 && string.IsNullOrWhiteSpace(fields["address"])) return null;
        bool In(string? text) => text is not null && spoken.Count > 0 &&
            spoken.All(v => LocationEnricher.Mentioned(v!, text));
        // A location spoken in the current call wins, even when the related call said it too.
        if (In(currentText)) return AddressExtractor.TransmissionSource;
        if (claimed == AddressExtractor.HistorySource)
            return In(relatedText) ? AddressExtractor.HistorySource : null;
        if (spoken.Count == 0) return AddressExtractor.TransmissionSource;
        // Labeled as spoken now but only found in the related call: it was inherited.
        return In(relatedText) ? AddressExtractor.HistorySource : null;
    }
}

/// <summary>Request checks and normalization for /v2/transmission.</summary>
public static class TransmissionV2Validation
{
    public const int MaxHistory = 10;
    public const int MaxHistoryTextLength = 6000;
    private const int MaxLabelLength = 100;
    private const int MaxSummaryLength = 500;

    public static DateTimeOffset? ParseTimestamp(string? value) =>
        DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed) ? parsed : null;

    /// <summary>
    /// Returns an error message, or null with <paramref name="history"/> set to the history
    /// ordered oldest first (by timestamp when every call has one, otherwise as given).
    /// </summary>
    public static string? Validate(TransmissionV2Request request, int maxTextLength,
        out IReadOnlyList<HistoryCall> history)
    {
        history = [];
        var current = request.Transmission;
        if (current is null) return "transmission is required.";
        if (string.IsNullOrWhiteSpace(current.Text) || current.Text.Length > maxTextLength)
            return $"transmission.text is required and must be at most {maxTextLength} characters.";
        if (Label(current.SourceAlias, current.TalkgroupAlias, current.SpeakerChain) is { } currentError)
            return "transmission." + currentError;
        if (!string.IsNullOrWhiteSpace(current.Timestamp) && ParseTimestamp(current.Timestamp) is null)
            return "transmission.timestamp must be an ISO 8601 date and time.";
        var now = ParseTimestamp(current.Timestamp);

        var items = request.History ?? [];
        if (items.Count > MaxHistory) return $"history may contain at most {MaxHistory} calls.";
        var total = 0;
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var at = $"history[{i}]";
            if (item is null) return $"{at} must be an object.";
            if (string.IsNullOrWhiteSpace(item.Text) || item.Text.Length > maxTextLength)
                return $"{at}.text is required and must be at most {maxTextLength} characters.";
            total += item.Text.Length;
            if (Label(item.SourceAlias, item.TalkgroupAlias, item.SpeakerChain, item.Id, item.CallType) is { } error)
                return $"{at}.{error}";
            if (item.Summary is { Length: > MaxSummaryLength } || item.Summary?.Any(char.IsControl) == true)
                return $"{at}.summary must be at most {MaxSummaryLength} characters without control characters.";
            if (!string.IsNullOrWhiteSpace(item.Timestamp))
            {
                if (ParseTimestamp(item.Timestamp) is not { } t)
                    return $"{at}.timestamp must be an ISO 8601 date and time.";
                if (now is { } n && t > n) return $"{at} is later than the current transmission.";
            }
        }
        if (total > MaxHistoryTextLength)
            return $"history text must total at most {MaxHistoryTextLength} characters.";
        history = items.All(h => ParseTimestamp(h.Timestamp) is not null)
            ? items.OrderBy(h => ParseTimestamp(h.Timestamp)).ToList()
            : items.ToList();
        return null;
    }

    private static string? Label(params string?[] values)
    {
        string[] names = ["sourceAlias", "talkgroupAlias", "speakerChain", "id", "callType"];
        for (var i = 0; i < values.Length; i++)
            if (values[i] is { } v && (v.Length > MaxLabelLength || v.Any(char.IsControl)))
                return $"{names[i]} must be at most {MaxLabelLength} characters without control characters.";
        return null;
    }
}

public static class LocationDefaults
{
    public static string? Normalize(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    public static bool Valid(string? city, string? state) => new[] { city, state }
        .All(v => v is null || v.Length <= 100 && !v.Any(char.IsControl) && !v.Contains(','));
    public const string Error = "Default city/state must be at most 100 characters without commas or control characters.";

    /// <summary>Blank means "not supplied" on every endpoint; values are case-insensitive.</summary>
    public static string? NormalizeService(string? value) => Normalize(value)?.ToLowerInvariant();
    public static bool ValidService(string? service) => service is null or "police" or "fire";
    public const string ServiceError = "Service must be police or fire when supplied.";
}
