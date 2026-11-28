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
        var fields = extraction.Fields;
        var currentText = current.Text!;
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
