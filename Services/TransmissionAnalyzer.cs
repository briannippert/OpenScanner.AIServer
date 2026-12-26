using System.Text.RegularExpressions;
using OpenScanner.AIServer.Api;

namespace OpenScanner.AIServer.Services;

public sealed class TransmissionAnalyzer(AddressExtractor extractor, LocationEnricher locations, Gazetteer gazetteer)
{
    public async Task<TransmissionResponse?> AnalyzeAsync(string text, string? service,
        string? defaultCity, string? defaultState, CancellationToken ct)
    {
        if (FireTerms.OnlyHail(text) || RoutineTraffic.OnlyAcknowledges(text)) return null;
        var fields = await extractor.ExtractTransmissionAsync(text, service, ct) ?? UnlabeledHospitalRun(text, service);
        if (fields is null) return null;
        RequireSupport(fields, text, null);
        LabelHospitalRun(fields, text);
        var location = await locations.EnrichAsync(fields, text, ct, defaultCity, defaultState);
        return new TransmissionResponse(fields["callType"]!, fields["service"], fields["summary"]!,
            fields["incidentStatus"], location);
    }

    /// <summary>
    /// An alarm or fire needs support in the call's own words, or a linked earlier call of that
    /// type. Without either, the model picked it from a name ("Fire Alarm", "Rye Fire") or from
    /// unrelated calls on the channel: use the linked call's type, else the one of the two the
    /// words do support ("a Christmas tree catching on fire" is no alarm), else "other".
    /// </summary>
    private static void RequireSupport(Dictionary<string, string?> fields, string text, string? linkedType)
    {
        if (fields["callType"] == linkedType || FireTerms.Supports(fields["callType"], text)) return;
        fields["callType"] = linkedType is not null && AddressExtractor.AllowedCallTypes(fields["service"]).Contains(linkedType)
            ? linkedType
            : new[] { "fire", "alarm" }.FirstOrDefault(t => FireTerms.Supports(t, text)) ?? "other";
    }

    /// <summary>A hospital run the model took for chatter, described by its own words; null for anything else.</summary>
    private static Dictionary<string, string?>? UnlabeledHospitalRun(string text, string? service)
    {
        if (service != "fire" || !RoutineTraffic.HospitalRun(text)) return null;
        var said = FireTerms.Normalize(text).ReplaceLineEndings(" ").Trim();
        var fields = LocationFields.ToDictionary(f => f, _ => (string?)null);
        fields["callType"] = "other";   // until LabelHospitalRun, so that linking treats it as a follow-up
        fields["service"] = service;
        fields["incidentStatus"] = null;
        fields["summary"] = said.Length <= 200 ? said : said[..200].TrimEnd() + "...";
        return fields;
    }

    /// <summary>A hospital run on a fire channel is medical unless the call reports something more specific.</summary>
    private static void LabelHospitalRun(Dictionary<string, string?> fields, string text)
    {
        if (fields["service"] != "fire" || !RoutineTraffic.HospitalRun(text)) return;
        if (fields["callType"] is "other" or "rescue" ||
            fields["callType"] == "alarm" && !FireTerms.Supports("alarm", text))
            fields["callType"] = "medical";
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
        if (FireTerms.OnlyHail(current.Text!) || RoutineTraffic.OnlyAcknowledges(current.Text!)) return null;
        var radios = new RadioUnits(current, history);
        var extraction = await extractor.ExtractTransmissionWithContextAsync(current, history, radios, service, ct);
        if (extraction is null)
        {
            if (UnlabeledHospitalRun(current.Text!, service) is not { } run) return null;
            extraction = new AddressExtractor.ContextExtraction(run, null, null);
        }
        var currentText = current.Text!;
        // The address decides before the model does: it links "73 East Averill Street" to a call at 14
        // Averill Street, or to nothing, moments after a dispatch to 73 East Haverhill Street.
        if (SameAddressFollowUp(current, history, extraction.RelatedCallIndex) is { } addressIndex)
            extraction = extraction with { RelatedCallIndex = addressIndex };
        // A call that gives its own address starts another incident, whoever is speaking. The answer
        // already describes this call, so only the link goes.
        if (extraction.RelatedCallIndex is { } elsewhere && StatesOtherAddress(currentText, extraction.Fields, history[elsewhere]))
            extraction = extraction with { RelatedCallIndex = null };
        // On a busy channel the model links calls by topic alone ("Cell 213." to a traffic stop
        // ten minutes earlier) and then describes the earlier call. A link is kept only with
        // evidence both calls share; otherwise the call is analyzed alone, as /transmission does.
        if (extraction.RelatedCallIndex is { } claimedIndex &&
            !LinkSupported(current, claimedIndex, history, extraction.Fields, radios, AreaNames(current, history, defaultCity, defaultState)))
        {
            var alone = await extractor.ExtractTransmissionAsync(currentText, service, ct) ?? UnlabeledHospitalRun(currentText, service);
            if (alone is null) return null;
            extraction = new AddressExtractor.ContextExtraction(alone, null, AddressExtractor.TransmissionSource);
        }
        // The model often leaves an obvious follow-up unlinked: the same field radio still
        // working the incident it was on. Link it when nothing says it is a new incident.
        if (extraction.RelatedCallIndex is null && UnitFollowUp(current, history, extraction.Fields, radios) is { } unitIndex)
            extraction = extraction with { RelatedCallIndex = unitIndex };
        if (extraction.RelatedCallIndex is null && service == "police" &&
            !RoutineTraffic.SaysNothing(currentText, service) && NumberFollowUp(current, history, extraction.Fields) is { } numberIndex)
            extraction = extraction with { RelatedCallIndex = numberIndex };
        // Nor does it link a detail that follows moments later without naming the unit or place.
        if (extraction.RelatedCallIndex is null &&
            TopicFollowUp(current, history, extraction.Fields, AreaNames(current, history, defaultCity, defaultState)) is { } topicIndex)
            extraction = extraction with { RelatedCallIndex = topicIndex };
        var fields = extraction.Fields;
        // A linked follow-up the model could only call "other" continues the related incident.
        if (fields["callType"] == "other" && extraction.RelatedCallIndex is { } linked &&
            LocationDefaults.Normalize(history[linked].CallType) is { } earlier &&
            AddressExtractor.AllowedCallTypes(fields["service"]).Contains(earlier) && earlier != "other")
            fields["callType"] = earlier;
        RequireSupport(fields, currentText, extraction.RelatedCallIndex is { } supporting
            ? LocationDefaults.Normalize(history[supporting].CallType) : null);
        LabelHospitalRun(fields, currentText);
        var relatedText = extraction.RelatedCallIndex is { } index ? history[index].Text! : null;
        var source = AttributeLocation(fields, extraction.LocationSource, currentText, relatedText);
        if (source is null)
            foreach (var field in LocationFields) fields[field] = null;
        // Belonging to nothing, with no type or place, a hail or a license check is no incident.
        if (source is null && extraction.RelatedCallIndex is null && fields["callType"] == "other" &&
            RoutineTraffic.SaysNothing(currentText, fields["service"])) return null;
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
            extraction.RelatedCallIndex is { } i ? LocationDefaults.Normalize(history[i].Id) : null, source,
            source == AddressExtractor.TransmissionSource && ExplainedCalls(current, history, fields, extraction.RelatedCallIndex,
                AreaNames(current, history, defaultCity, defaultState)) is { Count: > 0 } explained ? explained : null);
    }

    /// <summary>
    /// The calls of the last few minutes that could not be placed until this one said where: "EMD
    /// pending for Madeline Court", then the dispatch to 4 Madeline Court. They share uncommon words
    /// with it, and have no address and no incident with other calls.
    /// </summary>
    internal static IReadOnlyList<string> ExplainedCalls(TransmissionCall current, IReadOnlyList<HistoryCall> history,
        Dictionary<string, string?> fields, int? relatedIndex, IReadOnlySet<string> areaNames)
    {
        if (TransmissionV2Validation.ParseTimestamp(current.Timestamp) is not { } now) return [];
        return history.Where((call, i) => i != relatedIndex && LocationDefaults.Normalize(call.Id) is not null &&
            LocationDefaults.Normalize(call.CallType) is not null && LocationDefaults.Normalize(call.Address) is null &&
            (LocationDefaults.Normalize(call.IncidentId) is not { } incident || incident == call.Id) &&
            TransmissionV2Validation.ParseTimestamp(call.Timestamp) is { } then && now - then <= TopicWindow &&
            !StatesOtherAddress(current.Text!, fields, call) && SharedWords.SameTopic(current.Text!, call.Text!, areaNames))
            .Select(call => call.Id!.Trim()).ToList();
    }

    // Ten-codes ("10-4", "10-1") are status words shared by every call, not identities.
    private static readonly Regex TenCode = new(@"\b10\s*-\s*\d{1,3}\b", RegexOptions.Compiled);
    // Clock times ("10:44", written by the transcript correction) change from call to call.
    private static readonly Regex ClockTime = new(@"\b\d{1,2}:\d{2}\b", RegexOptions.Compiled);
    // Road numbers ("Route 28", "I-93", "exit 3") name a road every call on the channel uses.
    private static readonly Regex RoadNumber = new(
        @"\b(?:route|rte|rt|highway|hwy|interstate|exit|i)\s*-?\s*\d+[a-z]?\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    // Unit and house numbers, including spoken digit groups ("1-6-3" is unit 163).
    private static readonly Regex NumberGroup = new(@"(?<![\d-])\d+(?:\s*-\s*\d+)*(?![\d-])", RegexOptions.Compiled);
    private static readonly Regex Apparatus = new(
        @"\b(engine|rescue|medic|ambulance|tower|ladder|truck|squad|car|battalion|chief|utility|tanker|forestry)\s*(\d+)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // A tower ladder is one truck with two names: dispatched as "Tower Ladder 1", it answers as "Tower 1".
    private static readonly Regex TowerLadder = new(@"\btower[\s,-]+ladder(?=[\s,-]*(?:\d|one\b|two\b|three\b|four\b|five\b))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>The text with a tower ladder called by its short name, "Tower 1".</summary>
    [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(text))]
    internal static string? ShortUnitNames(string? text) => text is null ? null : TowerLadder.Replace(text, "Tower");

    /// <summary>Unit identities and numbers a call names: "engine1", "163", "16".</summary>
    internal static HashSet<string> Identities(string? text)
    {
        var found = new HashSet<string>();
        if (string.IsNullOrWhiteSpace(text)) return found;
        text = ShortUnitNames(text);
        foreach (Match m in Apparatus.Matches(text)) found.Add(m.Groups[1].Value.ToLowerInvariant() + m.Groups[2].Value);
        foreach (Match m in NumberGroup.Matches(RoadNumber.Replace(TenCode.Replace(ClockTime.Replace(text, " "), " "), " ")))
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

    // Parts of street names that say nothing about which street.
    private static readonly HashSet<string> StreetWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "street", "st", "road", "rd", "avenue", "ave", "drive", "dr", "lane", "ln", "court", "ct", "circle", "cir", "way",
        "boulevard", "blvd", "place", "pl", "terrace", "ter", "route", "highway", "north", "south", "east", "west", "county"
    };

    /// <summary>
    /// Names every incident in the area shares, so no evidence that two calls are one: the words of
    /// the channel's towns, state and talkgroups ("Rockingham", "New Hampshire").
    /// </summary>
    private HashSet<string> AreaNames(TransmissionCall current, IReadOnlyList<HistoryCall> history, string? city, string? state)
    {
        var code = LocationDefaults.Normalize(state) ?? "";
        IEnumerable<string?> names =
        [
            city, code, code.ToUpperInvariant() switch { "NH" => "New Hampshire", "MA" => "Massachusetts Mass", "ME" => "Maine", _ => null },
            current.TalkgroupAlias, .. history.Select(h => h.TalkgroupAlias),
            .. (gazetteer.RegionTowns(city, state) ?? []).Select(t => t.City)
        ];
        return names.OfType<string>().SelectMany(n => Regex.Matches(n.ToLowerInvariant(), @"[a-z][\w']*").Select(m => m.Value)).ToHashSet();
    }

    internal static readonly Regex HouseAddress = new(
        @"\b(?<house>\d+(?:\s*-\s*\d+)*)[,\s-]+(?<street>(?:[A-Z][\w']*\s+){1,3}?)(?:Street|St|Road|Rd|Avenue|Ave|Drive|Dr|Lane|Ln|Court|Ct|Circle|Way|Boulevard|Blvd|Place|Terrace)\b",
        RegexOptions.Compiled);
    private static readonly Regex Correction = new(@"\b(correct(ion|ed|ing)?|make that|should be|instead of|update[ds]?)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Whether the current call gives a house number and street that are both clearly different from
    /// the related call's. One of them differing is usually one address heard two ways ("12 Oakdell
    /// Road", "12 Oakdale Road"). A hospital run or a corrected address names a second address of
    /// the same incident.
    /// </summary>
    internal static bool StatesOtherAddress(string text, Dictionary<string, string?> fields, HistoryCall related)
    {
        if (string.IsNullOrWhiteSpace(fields["houseNumber"]) || string.IsNullOrWhiteSpace(fields["street"]) ||
            !LocationEnricher.Mentioned(fields["street"]!, text) || Correction.IsMatch(text) || RoutineTraffic.HospitalRun(text))
            return false;
        var house = Digits(fields["houseNumber"]!);
        var street = StreetName(fields["street"]!);
        // The number must be spoken too: the model sometimes completes an address from history.
        if (house.Length == 0 || street.Length == 0 || !NumberGroup.Matches(text).Any(m => Digits(m.Value) == house)) return false;
        var theirs = HouseAddress.Matches($"{related.Text}\n{related.Address}");
        return theirs.Count > 0 && theirs.All(m => Digits(m.Groups["house"].Value) != house) && !NumberGroup.Matches($"{related.Text} {related.Address}").Any(m => Digits(m.Value) == house) &&
            !LocationEnricher.Mentioned(fields["street"]!, $"{related.Text} {related.Address}") &&
            theirs.All(m => !SoundsAlike(street, StreetName(m.Groups["street"].Value)));
    }

    private static readonly Regex RoadName = new(
        @"\b(?<name>[A-Z][\w']+)\s+(?<type>Street|Road|Avenue|Drive|Lane|Court|Circle|Way|Boulevard|Terrace)\b", RegexOptions.Compiled);
    private static HashSet<string> RoadNames(string text) =>
        RoadName.Matches(text).Select(m => $"{m.Groups["name"].Value} {m.Groups["type"].Value}".ToLowerInvariant()).ToHashSet();

    /// <summary>License plates and phone numbers: five digits or more read as one number.</summary>
    private static HashSet<string> Plates(string text) =>
        NumberGroup.Matches(text).Select(m => Digits(m.Value)).Where(d => d.Length is >= 5 and <= 10).ToHashSet();

    private static HashSet<string> HouseNumbers(string text) =>
        HouseAddress.Matches(text).Select(m => Digits(m.Groups["house"].Value)).ToHashSet();

    private static string Digits(string value) => Regex.Replace(value, @"\D", "");

    internal static string StreetName(string street) => string.Concat(Regex.Matches(street.ToLowerInvariant(), @"[a-z0-9]+")
        .Select(m => m.Value).Where(w => !StreetWords.Contains(w)));

    /// <summary>Two spellings a transcription could give one street: at most 40% of the letters differ.</summary>
    internal static bool SoundsAlike(string a, string b)
    {
        var previous = Enumerable.Range(0, b.Length + 1).ToArray();
        for (var i = 1; i <= a.Length; i++)
        {
            var row = new int[b.Length + 1];
            row[0] = i;
            for (var j = 1; j <= b.Length; j++)
                row[j] = Math.Min(Math.Min(row[j - 1], previous[j]) + 1, previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            previous = row;
        }
        return previous[b.Length] * 5 <= Math.Max(a.Length, b.Length) * 2;
    }

    /// <summary>Capitalized names in a call ("Dick's", "Lancelot"), without radio vocabulary or words like "Road".</summary>
    internal static HashSet<string> Names(string? text) =>
        string.IsNullOrWhiteSpace(text) ? [] : ProperName.Matches(text).Select(m => m.Value.ToLowerInvariant())
            .Where(w => !RadioWords.Contains(w) && (w == "st" || !StreetWords.Contains(w))).ToHashSet(); // "St. Joe's"

    /// <summary>
    /// Whether the current call shares evidence with the history call the model linked it to:
    /// a field radio heard in both, a unit name or number both calls say (not one heard across
    /// most of the channel), the extracted street or place spoken in both, a name both calls say
    /// that is not heard across most of the channel, or a fire-ground progress report on the most
    /// recent substantive call. When both calls have field radios and none is shared, only a unit
    /// or a location named in both texts keeps the link: two radios talking about different
    /// things are usually two incidents.
    /// </summary>
    internal static bool LinkSupported(TransmissionCall current, int relatedIndex, IReadOnlyList<HistoryCall> history,
        Dictionary<string, string?> fields, RadioUnits radios, IReadOnlySet<string> areaNames)
    {
        var related = history[relatedIndex];
        if (radios.Shared(relatedIndex)) return true;
        var disjoint = radios.Disjoint(relatedIndex);
        string Both(string? text, string? alias) => $"{text} {alias}";
        var mine = Identities(Both(current.Text, current.SourceAlias));
        mine.IntersectWith(Identities(Both(related.Text, related.SourceAlias)));
        // A number heard in most of the channel ("28", a shared callsign) identifies nothing.
        if (mine.Any(id => history.Count < 4 || history.Count(h => Identities(h.Text).Contains(id)) * 2 <= history.Count))
            return true;
        foreach (var name in new[] { fields["street"], fields["placeName"] })
            if (!string.IsNullOrWhiteSpace(name) && LocationEnricher.Mentioned(name, current.Text!) &&
                LocationEnricher.Mentioned(name, related.Text!))
                return true;
        // The same house number on a street, however the street was heard ("8 Birch Court", "8 Burchell Court").
        if (HouseNumbers(current.Text!).Overlaps(HouseNumbers(related.Text!))) return true;
        if (Plates(current.Text!).Overlaps(Plates(related.Text!))) return true;
        if (disjoint) return false;
        // A road named in full, even one whose words alone mean nothing ("West Road").
        var roads = RoadNames(current.Text!);
        roads.IntersectWith(RoadNames(related.Text!));
        if (roads.Any(road => history.Count < 4 || history.Count(h => RoadNames(h.Text!).Contains(road)) * 2 <= history.Count)) return true;
        // A name shared by both calls, unless it is everywhere on the channel ("Salem").
        var shared = Names(current.Text);
        shared.IntersectWith(Names(related.Text));
        shared.ExceptWith(areaNames);
        if (shared.Any(name => history.Count(h => Names(h.Text).Contains(name)) * 2 <= history.Count)) return true;
        return Progress.IsMatch(current.Text!) && ReferenceEquals(related,
            history.LastOrDefault(h => LocationDefaults.Normalize(h.CallType) is not null));
    }

    // A unit finishing its assignment; its next call is a new incident.
    private static readonly Regex Cleared = new(
        @"\b(clear(ed|ing)?|available|in service|in quarters|returning)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    // Dispatch wording that starts an incident rather than continuing one.
    private static readonly Regex NewDispatch = new(
        @"\b(caller|callers|respond(ing)? to|in the area of|report(s|ing)? (of|a|an)|complaint|for an? (report|possible)|" +
        @"(first|new|another|traffic) stop|10-38)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    // How long a unit stays on one incident without a call saying it cleared.
    private static readonly TimeSpan UnitAssignment = TimeSpan.FromMinutes(60);

    /// <summary>
    /// The newest history call that the current call continues by radio: an analyzed incident call
    /// in which a field radio of the current call was heard, with no call since in which that
    /// radio cleared, when the current call is not a new dispatch and names no other location.
    /// Null when there is none.
    /// </summary>
    internal static int? UnitFollowUp(TransmissionCall current, IReadOnlyList<HistoryCall> history,
        Dictionary<string, string?> fields, RadioUnits radios)
    {
        if (radios.Current.Count == 0 || NewDispatch.IsMatch(current.Text!)) return null;
        var now = TransmissionV2Validation.ParseTimestamp(current.Timestamp);
        var spoken = SpokenFields.Select(f => fields[f]).Where(v => !string.IsNullOrWhiteSpace(v) &&
            LocationEnricher.Mentioned(v!, current.Text!)).ToList();
        for (var i = history.Count - 1; i >= 0; i--)
        {
            var call = history[i];
            if (!radios.Shared(i)) continue;
            if (now is { } n && TransmissionV2Validation.ParseTimestamp(call.Timestamp) is { } t && n - t > UnitAssignment)
                return null;
            // A radio that cleared in this call or after it is no longer on its incident.
            if (Cleared.IsMatch(call.Text!)) return null;
            if (LocationDefaults.Normalize(call.CallType) is not { } earlier) continue;
            if (fields["callType"] is { } type && type != "other" && type != earlier) return null;
            if (spoken.Any(v => !LocationEnricher.Mentioned(v!, $"{call.Text} {call.Address}"))) return null;
            return i;
        }
        return null;
    }

    // An officer's number opens a sentence or follows a town: "Rockingham, Kingston, 363.", "3-6-3, the
    // complaint is swerving". Not the start of a plate or phone number.
    private static readonly Regex OfficerNumber = new(
        @"(?:^|[.?!,]\s+)(?:[A-Z][a-z]+,?\s+)?(?<number>[1-9]-\d-\d|[1-9]\d\d)(?=\s*(?:[,.?!]|$))(?!\s*[,.]?\s*\d)", RegexOptions.Compiled);
    private static readonly Regex OnRoad = new(@"\b(?:on|towards?|along|route|rte)\s+(?<number>\d{3})\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly TimeSpan OfficerWindow = TimeSpan.FromMinutes(10);

    private static HashSet<string> Officers(string text)
    {
        var found = OfficerNumber.Matches(text).Select(m => Digits(m.Groups["number"].Value)).ToHashSet();
        found.ExceptWith(OnRoad.Matches(text).Select(m => m.Groups["number"].Value));
        return found;
    }

    /// <summary>
    /// The newest incident call of the last ten minutes that names the same officer by number, unless
    /// the officer cleared or the current call is of another type or place. Officers change cars, so
    /// a radio does not follow them, but their number does. Null when there is none.
    /// </summary>
    internal static int? NumberFollowUp(TransmissionCall current, IReadOnlyList<HistoryCall> history, Dictionary<string, string?> fields)
    {
        var officers = Officers(current.Text!);
        if (officers.Count == 0 || TransmissionV2Validation.ParseTimestamp(current.Timestamp) is not { } now) return null;
        var roads = OnRoad.Matches(string.Join('\n', history.Select(h => h.Text).Append(current.Text))).Select(m => m.Groups["number"].Value);
        officers.ExceptWith(roads);
        for (var i = history.Count - 1; i >= 0; i--)
        {
            var call = history[i];
            if (TransmissionV2Validation.ParseTimestamp(call.Timestamp) is not { } then || now - then > OfficerWindow) return null;
            if (!officers.Overlaps(Officers(call.Text!))) continue;
            if (Cleared.IsMatch(call.Text!)) return null;
            if (LocationDefaults.Normalize(call.CallType) is not { } earlier) continue;
            if (fields["callType"] is { } type && type != "other" && type != earlier) return null;
            if (SpokenFields.Select(f => fields[f]).Any(v => !string.IsNullOrWhiteSpace(v) && LocationEnricher.Mentioned(v, current.Text!) &&
                !LocationEnricher.Mentioned(v, $"{call.Text} {call.Address}"))) return null;
            return i;
        }
        return null;
    }

    private static readonly TimeSpan SameAddressWindow = TimeSpan.FromMinutes(15);

    /// <summary>
    /// The newest incident call of the last few minutes at the address the current call gives: the same
    /// house number on a street that sounds the same. Null when there is none, or when the call it is
    /// already linked to (<paramref name="linked"/>) is at that address too.
    /// </summary>
    internal static int? SameAddressFollowUp(TransmissionCall current, IReadOnlyList<HistoryCall> history, int? linked)
    {
        var mine = Addresses(current.Text!);
        if (mine.Count == 0 || TransmissionV2Validation.ParseTimestamp(current.Timestamp) is not { } now) return null;
        bool Same(HistoryCall call) => Addresses(call.Text!).Any(theirs =>
            mine.Any(own => own.House == theirs.House && SoundsAlike(own.Street, theirs.Street)));
        if (linked is { } index && Same(history[index])) return null;
        for (var i = history.Count - 1; i >= 0; i--)
        {
            if (TransmissionV2Validation.ParseTimestamp(history[i].Timestamp) is not { } then || now - then > SameAddressWindow) return null;
            if (LocationDefaults.Normalize(history[i].CallType) is not null && Same(history[i])) return i;
        }
        return null;
    }

    private static List<(string House, string Street)> Addresses(string text) =>
        HouseAddress.Matches(text).Select(m => (Digits(m.Groups["house"].Value), StreetName(m.Groups["street"].Value)))
            .Where(a => a.Item2.Length > 0).ToList();

    // How soon a detail follows the call it is about.
    private static readonly TimeSpan TopicWindow = TimeSpan.FromMinutes(3);

    /// <summary>
    /// The newest incident call of the last few minutes that is about the same thing as the current
    /// one by the uncommon words both say: "blood pressure is high" after an ambulance was sent for
    /// blood pressure. Only for a call that gives no place of its own. Null when there is none.
    /// </summary>
    internal static int? TopicFollowUp(TransmissionCall current, IReadOnlyList<HistoryCall> history,
        Dictionary<string, string?> fields, IReadOnlySet<string> areaNames)
    {
        if (TransmissionV2Validation.ParseTimestamp(current.Timestamp) is not { } now) return null;
        if (SpokenFields.Any(f => !string.IsNullOrWhiteSpace(fields[f]) && LocationEnricher.Mentioned(fields[f]!, current.Text!))) return null;
        for (var i = history.Count - 1; i >= 0; i--)
        {
            if (TransmissionV2Validation.ParseTimestamp(history[i].Timestamp) is not { } then || now - then > TopicWindow) return null;
            if (LocationDefaults.Normalize(history[i].CallType) is not null &&
                SharedWords.SameTopic(current.Text!, history[i].Text!, areaNames)) return i;
        }
        return null;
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
    public const int DefaultHistoryCalls = 10, MaxHistoryCalls = 50;
    public const int DefaultHistoryCharacters = 6000, MaxHistoryCharacters = 40000;

    /// <summary>
    /// How much history a request may carry (Address:MaxHistoryCalls and Address:MaxHistoryCharacters).
    /// More history gives the model more to link to, at the cost of a slower answer and, past
    /// the context window, history the model never sees.
    /// </summary>
    public static (int Calls, int Characters) HistoryLimits(IConfiguration config) =>
        (Math.Clamp(config.GetValue("Address:MaxHistoryCalls", DefaultHistoryCalls), 1, MaxHistoryCalls),
         Math.Clamp(config.GetValue("Address:MaxHistoryCharacters", DefaultHistoryCharacters), 1000, MaxHistoryCharacters));
    private const int MaxLabelLength = 100;
    private const int MaxSummaryLength = 500;
    private const int MaxAddressLength = 200;

    public static DateTimeOffset? ParseTimestamp(string? value) =>
        DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed) ? parsed : null;

    /// <summary>
    /// Returns an error message, or null with <paramref name="history"/> set to the history
    /// ordered oldest first (by timestamp when every call has one, otherwise as given).
    /// </summary>
    public static string? Validate(TransmissionV2Request request, int maxTextLength,
        (int Calls, int Characters) limits, out IReadOnlyList<HistoryCall> history)
    {
        history = [];
        var current = request.Transmission;
        if (current is null) return "transmission is required.";
        if (string.IsNullOrWhiteSpace(current.Text) || current.Text.Length > maxTextLength)
            return $"transmission.text is required and must be at most {maxTextLength} characters.";
        if (Label(current.SourceAlias, current.TalkgroupAlias, current.SpeakerChain) is { } currentError)
            return "transmission." + currentError;
        if (SpeakersError(current.Speakers) is { } currentSpeakers) return "transmission." + currentSpeakers;
        if (!string.IsNullOrWhiteSpace(current.Timestamp) && ParseTimestamp(current.Timestamp) is null)
            return "transmission.timestamp must be an ISO 8601 date and time.";
        var now = ParseTimestamp(current.Timestamp);

        var items = request.History ?? [];
        if (items.Count > limits.Calls) return $"history may contain at most {limits.Calls} calls.";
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
            if (SpeakersError(item.Speakers) is { } speakers) return $"{at}.{speakers}";
            if (item.IncidentId is { } incident && (incident.Length > MaxLabelLength || incident.Any(char.IsControl)))
                return $"{at}.incidentId must be at most {MaxLabelLength} characters without control characters.";
            if (item.Address is { } address && (address.Length > MaxAddressLength || address.Any(char.IsControl)))
                return $"{at}.address must be at most {MaxAddressLength} characters without control characters.";
            if (LocationDefaults.Normalize(item.IncidentStatus) is { } status && !AddressExtractor.IncidentStatuses.Contains(status))
                return $"{at}.incidentStatus must be one of {string.Join(", ", AddressExtractor.IncidentStatuses)}.";
            if (item.Summary is { Length: > MaxSummaryLength } || item.Summary?.Any(char.IsControl) == true)
                return $"{at}.summary must be at most {MaxSummaryLength} characters without control characters.";
            if (!string.IsNullOrWhiteSpace(item.Timestamp))
            {
                if (ParseTimestamp(item.Timestamp) is not { } t)
                    return $"{at}.timestamp must be an ISO 8601 date and time.";
                if (now is { } n && t > n) return $"{at} is later than the current transmission.";
            }
        }
        if (total > limits.Characters)
            return $"history text must total at most {limits.Characters} characters.";
        history = items.All(h => ParseTimestamp(h.Timestamp) is not null)
            ? items.OrderBy(h => ParseTimestamp(h.Timestamp)).ToList()
            : items.ToList();
        return null;
    }

    public const int MaxSpeakers = 32;

    private static string? SpeakersError(IReadOnlyList<Speaker>? speakers)
    {
        if (speakers is null) return null;
        if (speakers.Count > MaxSpeakers) return $"speakers may contain at most {MaxSpeakers} radios.";
        for (var i = 0; i < speakers.Count; i++)
        {
            if (speakers[i] is not { Id: not null } speaker) return $"speakers[{i}].id is required.";
            if (speaker.Alias is { } a && (a.Length > MaxLabelLength || a.Any(char.IsControl)))
                return $"speakers[{i}].alias must be at most {MaxLabelLength} characters without control characters.";
        }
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
