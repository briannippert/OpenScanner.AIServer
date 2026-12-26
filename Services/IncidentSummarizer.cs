using System.Text.RegularExpressions;
using OpenScanner.AIServer.Api;

namespace OpenScanner.AIServer.Services;

/// <summary>
/// /v2/incident/summary: one summary for all transmissions of an incident. The model writes the
/// headline, summary and timeline; code decides the status and unit list and checks every fact
/// the model wrote against the transcripts. Facts that fail are dropped, never repaired.
/// </summary>
public sealed class IncidentSummarizer(AddressExtractor extractor, ILogger<IncidentSummarizer> logger)
{
    private static readonly HashSet<string> NotUnits = new(StringComparer.OrdinalIgnoreCase) { "dispatch", "everyone" };

    public async Task<IncidentSummaryResponse> SummarizeAsync(IReadOnlyList<IncidentCall> calls, string? service,
        CancellationToken ct)
    {
        string?[] Sources(IncidentCall c) => [c.Text, SpokenAges.Join(c.Text!), c.SourceAlias, c.TalkgroupAlias, c.Address];
        var all = calls.SelectMany(Sources).ToList();
        var draft = await extractor.SummarizeIncidentAsync(calls, service, ct);
        // Told what it made up, the model usually leaves it out. Only while nothing else needs the
        // model: a better sentence is not worth delaying live calls.
        var unsupported = Unsupported(draft, all);
        if (unsupported.Count > 0 && extractor.Idle)
        {
            try
            {
                var second = await extractor.SummarizeIncidentAsync(calls, service, ct, unsupported);
                if (Unsupported(second, all).Count < unsupported.Count) draft = second;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested &&
                ex is System.Text.Json.JsonException or HttpRequestException or OperationCanceledException)
            {
                logger.LogDebug(ex, "Second incident summary failed; keeping the first");
            }
        }

        // Timeline: one entry per call at most, each checked against its own call only.
        var timeline = new List<IncidentTimelineEntry>();
        var omitted = draft.Timeline.Count - draft.Timeline.DistinctBy(e => e.CallIndex).Count();
        foreach (var (index, unit, evt) in draft.Timeline.DistinctBy(e => e.CallIndex).OrderBy(e => e.CallIndex))
        {
            var call = calls[index];
            if (Grounding.Ungrounded(evt, Sources(call)).Count > 0 || Grounding.WithoutAbsenceClaims(evt, Sources(call)).Length == 0)
            {
                logger.LogDebug("Dropped an ungrounded incident timeline entry");
                omitted++;
                continue;
            }
            var spokenUnit = unit is not null && (string.Equals(unit, call.SourceAlias, StringComparison.OrdinalIgnoreCase)
                || LocationEnricher.Mentioned(unit, call.Text!)) && !NotUnits.Contains(unit) ? unit : null;
            timeline.Add(new IncidentTimelineEntry(call.Id!, call.Timestamp, spokenUnit, evt));
        }

        var summary = Grounding.EchoesInstructions(draft.Summary, AddressExtractor.IncidentInstructions, all)
            ? "" : Grounding.WithoutAbsenceClaims(Grounding.KeepGroundedSentences(draft.Summary, all), all);
        omitted += Grounding.SentenceCount(draft.Summary) - Grounding.SentenceCount(summary);
        var callType = PickType(draft.CallType, calls, service);
        // Nothing usable from the model: what the dispatch call was about, else the timeline.
        if (summary.Length == 0)
            summary = DispatchSummary(calls, Sources);
        if (summary.Length == 0)
            summary = string.Join("; ", timeline.Select(t => t.Event.TrimEnd('.'))) + (timeline.Count > 0 ? "." : "");
        if (summary.Length == 0) throw new System.Text.Json.JsonException("Model returned no grounded incident summary.");

        var headlineOk = draft.Headline.Length > 0 && Grounding.Ungrounded(draft.Headline, all).Count == 0 &&
            !Grounding.EchoesInstructions(draft.Headline, AddressExtractor.IncidentInstructions, all) &&
            !NamesOtherType(draft.Headline, callType);
        if (!headlineOk) omitted++;
        var headline = headlineOk ? draft.Headline : FallbackHeadline(callType, calls);

        if (MapAddress.Of(calls) is { } map)
        {
            headline = headlineOk ? map.CorrectHeadline(headline) : FallbackHeadline(callType, [.. calls.Select(c => c with { Address = map.Text })]);
            summary = map.Correct(summary);
            timeline = timeline.ConvertAll(t => t with { Event = map.Correct(t.Event) });
        }

        // The latest explicitly stated status, from the per-call analysis; never the model's guess.
        var status = calls.Select(c => LocationDefaults.Normalize(c.IncidentStatus)).LastOrDefault(s => s is not null);
        var units = timeline.Select(t => t.Unit).Concat(calls.Select(c => LocationDefaults.Normalize(c.SourceAlias)))
            .Where(u => u is not null && !NotUnits.Contains(u)).Select(u => u!)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return new IncidentSummaryResponse(headline, summary, callType, status, units, timeline, omitted);
    }

    /// <summary>What the headline and summary state that no transmission said.</summary>
    private static IReadOnlyList<string> Unsupported(AddressExtractor.IncidentDraft draft, IReadOnlyCollection<string?> all) =>
        Grounding.Ungrounded(draft.Headline, all).Concat(Grounding.Ungrounded(draft.Summary, all)).Distinct().ToList();

    /// <summary>
    /// The incident's type. Each call's earlier analysis votes, the first (the dispatch) twice, and
    /// so does the model's pick, which wins a tie. One reading of the whole incident is often
    /// swayed by a word ("fire alarm" the radio name); a type most calls were given is not. An
    /// alarm or fire that no transmission describes does not count.
    /// </summary>
    internal static string? PickType(string? picked, IReadOnlyList<IncidentCall> calls, string? service)
    {
        var allowed = AddressExtractor.AllowedCallTypes(service);
        var said = string.Join(". ", calls.Select(c => c.Text));
        bool Counts(string? type) => type is not null and not "other" && allowed.Contains(type) && FireTerms.Supports(type, said);
        var votes = calls.Select(c => LocationDefaults.Normalize(c.CallType)?.ToLowerInvariant()).Where(Counts).ToList();
        if (votes.Count > 0) votes.Add(votes[0]);
        if (Counts(picked)) votes.Add(picked);
        return votes.GroupBy(t => t).OrderByDescending(g => g.Count()).ThenByDescending(g => g.Key == picked)
            .Select(g => g.Key).FirstOrDefault() ?? (picked is null ? null : "other");
    }

    // Headline words that claim a type. Only types easily taken for each other are listed.
    private static readonly (string Type, Regex Words)[] TypeWords =
    [
        ("alarm", new(@"\b(alarms?|detector|activation)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("fire", new(@"\bfires?\b(?!\s+(alarm|department|station|engine))", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("medical", new(@"\bmedical\b(?!\s+alarm)", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("traffic_collision", new(@"\b(crash|collision|accident)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("traffic_stop", new(@"\btraffic stop\b", RegexOptions.IgnoreCase | RegexOptions.Compiled))
    ];

    /// <summary>Whether the headline calls the incident one of the types above, and not the one decided.</summary>
    private static bool NamesOtherType(string headline, string? callType)
    {
        var named = TypeWords.Where(t => t.Words.IsMatch(headline)).Select(t => t.Type).ToList();
        return named.Count > 0 && TypeWords.Any(t => t.Type == callType) && !named.Contains(callType!);
    }

    /// <summary>The stored summary of the first call that has one, when its own call supports it; else empty.</summary>
    private static string DispatchSummary(IReadOnlyList<IncidentCall> calls, Func<IncidentCall, string?[]> sources) =>
        calls.FirstOrDefault(c => LocationDefaults.Normalize(c.CallType) is not null && LocationDefaults.Normalize(c.Summary) is not null)
            is { } first ? Grounding.KeepGroundedSentences(first.Summary!, sources(first)) : "";

    private static string FallbackHeadline(string? callType, IReadOnlyList<IncidentCall> calls)
    {
        var type = callType is null ? "Incident" : char.ToUpperInvariant(callType[0]) + callType[1..].Replace('_', ' ');
        var address = calls.Select(c => LocationDefaults.Normalize(c.Address)).FirstOrDefault(a => a is not null);
        return address is null ? type : $"{type} at {address}";
    }
}

/// <summary>Request checks and ordering for /v2/incident/summary.</summary>
public static class IncidentValidation
{
    public const int MaxCalls = 20;
    public const int MaxTotalText = 8000;
    private const int MaxLabel = 100;

    /// <summary>An error message, or null with the calls ordered by time (when every call has one).</summary>
    public static string? Validate(IncidentSummaryRequest request, int maxTextLength, out IReadOnlyList<IncidentCall> calls)
    {
        calls = [];
        var items = request.Calls ?? [];
        if (items.Count is 0 or > MaxCalls) return $"calls must contain 1 to {MaxCalls} transmissions.";
        var ids = new HashSet<string>();
        var total = 0;
        for (var i = 0; i < items.Count; i++)
        {
            var c = items[i];
            var at = $"calls[{i}]";
            if (c is null) return $"{at} must be an object.";
            if (string.IsNullOrWhiteSpace(c.Id) || c.Id.Length > MaxLabel || c.Id.Any(char.IsControl))
                return $"{at}.id is required and must be at most {MaxLabel} characters without control characters.";
            if (!ids.Add(c.Id)) return $"{at}.id is a duplicate.";
            if (string.IsNullOrWhiteSpace(c.Text) || c.Text.Length > maxTextLength)
                return $"{at}.text is required and must be at most {maxTextLength} characters.";
            total += c.Text.Length;
            foreach (var (name, value, max) in new[] { ("sourceAlias", c.SourceAlias, MaxLabel), ("talkgroupAlias", c.TalkgroupAlias, MaxLabel),
                         ("callType", c.CallType, MaxLabel), ("summary", c.Summary, 500), ("address", c.Address, 200), ("matchedAddress", c.MatchedAddress, 200) })
                if (value is { } v && (v.Length > max || v.Any(char.IsControl)))
                    return $"{at}.{name} must be at most {max} characters without control characters.";
            if (LocationDefaults.Normalize(c.IncidentStatus) is { } status && !AddressExtractor.IncidentStatuses.Contains(status))
                return $"{at}.incidentStatus must be one of {string.Join(", ", AddressExtractor.IncidentStatuses)}.";
            if (!string.IsNullOrWhiteSpace(c.Timestamp) && TransmissionV2Validation.ParseTimestamp(c.Timestamp) is null)
                return $"{at}.timestamp must be an ISO 8601 date and time.";
        }
        if (total > MaxTotalText) return $"calls text must total at most {MaxTotalText:N0} characters.";
        calls = items.All(c => TransmissionV2Validation.ParseTimestamp(c.Timestamp) is not null)
            ? items.OrderBy(c => TransmissionV2Validation.ParseTimestamp(c.Timestamp)).ToList()
            : items.ToList();
        return null;
    }
}
