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
        var draft = await extractor.SummarizeIncidentAsync(calls, service, ct);
        string?[] Sources(IncidentCall c) => [c.Text, c.SourceAlias, c.TalkgroupAlias, c.Address];
        var all = calls.SelectMany(Sources).ToList();

        // Timeline: one entry per call at most, each checked against its own call only.
        var timeline = new List<IncidentTimelineEntry>();
        var omitted = draft.Timeline.Count - draft.Timeline.DistinctBy(e => e.CallIndex).Count();
        foreach (var (index, unit, evt) in draft.Timeline.DistinctBy(e => e.CallIndex).OrderBy(e => e.CallIndex))
        {
            var call = calls[index];
            if (Grounding.Ungrounded(evt, Sources(call)).Count > 0)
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
            ? "" : Grounding.KeepGroundedSentences(draft.Summary, all);
        omitted += Grounding.SentenceCount(draft.Summary) - Grounding.SentenceCount(summary);
        if (summary.Length == 0)
            summary = string.Join("; ", timeline.Select(t => t.Event.TrimEnd('.'))) + (timeline.Count > 0 ? "." : "");
        if (summary.Length == 0) throw new System.Text.Json.JsonException("Model returned no grounded incident summary.");

        var callType = draft.CallType ?? calls.Select(c => LocationDefaults.Normalize(c.CallType))
            .Where(t => t is not null and not "other" && AddressExtractor.AllowedCallTypes(service).Contains(t))
            .GroupBy(t => t).OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault();
        var headlineOk = draft.Headline.Length > 0 && Grounding.Ungrounded(draft.Headline, all).Count == 0 &&
            !Grounding.EchoesInstructions(draft.Headline, AddressExtractor.IncidentInstructions, all);
        if (!headlineOk) omitted++;
        var headline = headlineOk ? draft.Headline : FallbackHeadline(callType, calls);

        // The latest explicitly stated status, from the per-call analysis; never the model's guess.
        var status = calls.Select(c => LocationDefaults.Normalize(c.IncidentStatus)).LastOrDefault(s => s is not null);
        var units = timeline.Select(t => t.Unit).Concat(calls.Select(c => LocationDefaults.Normalize(c.SourceAlias)))
            .Where(u => u is not null && !NotUnits.Contains(u)).Select(u => u!)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return new IncidentSummaryResponse(headline, summary, callType, status, units, timeline, omitted);
    }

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
                         ("callType", c.CallType, MaxLabel), ("summary", c.Summary, 500), ("address", c.Address, 200) })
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
