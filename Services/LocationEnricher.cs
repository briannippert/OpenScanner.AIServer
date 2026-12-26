using OpenScanner.AIServer.Api;
using System.Text.RegularExpressions;

namespace OpenScanner.AIServer.Services;

public sealed class LocationEnricher(GeocodeResolver resolver, PlaceGeocoder places, StreetGeocoder streets, Gazetteer gazetteer,
    ILogger<LocationEnricher> logger)
{
    public async Task<AddressResponse> EnrichAsync(Dictionary<string, string?> fields, string text, CancellationToken ct,
        string? defaultCity = null, string? defaultState = null)
    {
        var homeCity = LocationDefaults.Normalize(defaultCity) ?? places.DefaultCity;
        var homeState = LocationDefaults.Normalize(defaultState) ?? places.DefaultState;
        PlateStates.KeepSpokenLocality(fields, text, homeCity, homeState);
        var city = LocationDefaults.Normalize(fields["city"]) ?? homeCity;
        var state = LocationDefaults.Normalize(fields["state"]) ?? homeState;
        GeocodeMatch? geocode = null;
        var address = fields["address"];
        var placeName = fields["placeName"];
        // A model example or a previous call must never introduce a business into
        // a different transmission and route its lookup through the local directory.
        if (!string.IsNullOrWhiteSpace(placeName) && !Mentioned(placeName, text))
        {
            placeName = fields["placeName"] = null;
            logger.LogWarning("Discarded a place name absent from the transmission");
        }
        if (!string.IsNullOrWhiteSpace(fields["address"]) && NotAnAddress(fields["address"]!))
        {
            fields["address"] = null;
            logger.LogWarning("Discarded an address that is only a number, a ten-code or a cut-off phrase");
        }
        if (!string.IsNullOrWhiteSpace(placeName) && NotAPlace(placeName))
        {
            placeName = fields["placeName"] = null;
            logger.LogWarning("Discarded a place name that is a radio unit or an incident description");
        }
        // A channel covering several towns: lookups need the one this call is about.
        // Another state without a town: the channel's town is not in it ("Main Street in Mass" is not Salem, MA).
        var unknownTown = string.IsNullOrWhiteSpace(fields["city"]) && !Geo.SameState(state, homeState);
        if (gazetteer.RegionTowns(city, state) is { } members)
        {
            if (gazetteer.ResolveTown(members, text, fields["street"], placeName) is { } town)
            {
                city = fields["city"] = town.City;
                state = town.State;
            }
            else
            {
                unknownTown = true;
                // The region's name is a hint from the channel, not a city the call named.
                if (Geo.Same(fields["city"], city)) fields["city"] = null;
            }
        }
        var numberedStreet = !string.IsNullOrWhiteSpace(fields["houseNumber"]) &&
            !string.IsNullOrWhiteSpace(fields["street"]);
        var usePlaceLookup = !numberedStreet && !string.IsNullOrWhiteSpace(placeName) && placeName.Length <= 500;
        var streetOnly = string.IsNullOrWhiteSpace(fields["houseNumber"]) && !string.IsNullOrWhiteSpace(fields["street"]) && !usePlaceLookup;
        if (!unknownTown && ((!string.IsNullOrWhiteSpace(address) && address.Length <= 500) ||
            (!string.IsNullOrWhiteSpace(placeName) && placeName.Length <= 500) || streetOnly))
        {
            try
            {
                GeocodeResponse resolved;
                if (usePlaceLookup)
                    resolved = await resolver.ResolvePlaceAsync(placeName!, city, state,
                        text, ct);
                else if (streetOnly)
                {
                    // Two named streets: the corner itself when the gazetteer knows it.
                    geocode = (string.IsNullOrWhiteSpace(fields["crossStreet"]) ? null :
                        streets.ResolveIntersection(fields["street"]!, fields["crossStreet"]!, city, state))
                        ?? await streets.ResolveCenterAsync(fields["street"]!, city, state, ct);
                    resolved = new GeocodeResponse(false, []);
                }
                else
                {
                    (resolved, geocode) = await LookUpAsync(address!, city, state, fields["houseNumber"]);
                    // The model takes an apartment complex or a stray word after the street for a city
                    // ("393 Chestnut Street, Parkside West"). When no such town exists, the address is in the channel's.
                    if (geocode is null && resolved.Matches.Count == 0 && numberedStreet &&
                        !string.IsNullOrWhiteSpace(fields["city"]) && !Geo.Same(city, homeCity) && Geo.SameState(state, homeState) &&
                        gazetteer.RegionTowns(homeCity, homeState) is null && !await places.IsTownAsync(city, ct))
                    {
                        var line = $"{fields["houseNumber"]} {fields["street"]}";
                        var (local, found) = await LookUpAsync(line, homeCity, homeState, fields["houseNumber"]);
                        if ((found ?? local.SelectedMatch) is not null)
                        {
                            (resolved, geocode, city, state) = (local, found, homeCity, homeState);
                            fields["address"] = line;
                            fields["city"] = fields["postalCode"] = null;
                        }
                    }
                }
                geocode = Checked(geocode ?? resolved.SelectedMatch, resolved, fields["houseNumber"]);
                // "Eleven, one-one Henry Street" is transcribed as "1111 Henry Street". Only a number that
                // is nowhere to be found is read that way, and only when the address then exists.
                if (geocode is null && numberedStreet && SaidTwice(fields["houseNumber"]!) is { } once)
                {
                    var twice = fields["houseNumber"]!.Trim();
                    var (single, found) = await LookUpAsync($"{once} {fields["street"]}", city, state, once);
                    geocode = Checked(found ?? single.SelectedMatch, single, once);
                    if (geocode is not null)
                    {
                        fields["houseNumber"] = once;
                        fields["address"] = $"{once} {fields["street"]}";
                        if (fields.GetValueOrDefault("summary") is { } summary)
                            fields["summary"] = Regex.Replace(summary, $@"\b{twice}(?=,?\s+{Regex.Escape(fields["street"]!)})", once, RegexOptions.IgnoreCase);
                    }
                }
                if (geocode is not null && usePlaceLookup)
                {
                    fields["address"] = geocode.MatchedAddress;
                    fields["houseNumber"] = geocode.HouseNumber ?? fields["houseNumber"];
                    fields["street"] = geocode.Street ?? fields["street"];
                    fields["city"] = geocode.City ?? fields["city"];
                    fields["state"] = geocode.State ?? fields["state"];
                    fields["postalCode"] = geocode.PostalCode ?? fields["postalCode"];
                    fields["country"] = geocode.Country ?? fields["country"];
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException ||
                (ex is OperationCanceledException && !ct.IsCancellationRequested))
            {
                // Optional enrichment must not discard a successful extraction.
                logger.LogWarning("Automatic geocoding could not resolve the extracted address ({FailureType})", ex.GetType().Name);
            }
        }
        return new AddressResponse(fields["address"], fields["houseNumber"], fields["street"],
            fields["unit"], fields["city"], fields["state"], fields["postalCode"], fields["country"],
            fields["crossStreet"], geocode, placeName);

        // The match, unless it is not the address that was looked up.
        GeocodeMatch? Checked(GeocodeMatch? match, GeocodeResponse from, string? house)
        {
            if (match is not null && !string.IsNullOrWhiteSpace(house) &&
                !MatchesNumberedAddress(house, fields["street"], match, city, state, from.Matches.Count <= 1))
            {
                match = null;
                logger.LogWarning("Discarded a geocode conflicting with the extracted numbered street");
            }
            if (match is not null && !Plausible(match, city, state, homeCity, homeState))
            {
                match = null;
                logger.LogWarning("Discarded a geocode in another state or too far from the channel's area");
            }
            return match;
        }

        async Task<(GeocodeResponse Resolved, GeocodeMatch? Match)> LookUpAsync(string line, string inCity, string inState, string? house)
        {
            var query = string.Join(", ", new[] { line,
                ContainsLocality(line, inCity) ? null : inCity,
                ContainsLocality(line, inState) ? null : inState }
                .Where(v => !string.IsNullOrWhiteSpace(v)));
            var resolved = await resolver.ResolveAsync(query, text, ct);
            // Census answers an address it does not know with one from another state.
            if (resolved.SelectedMatch is { } far && !Plausible(far, inCity, inState, homeCity, homeState))
                resolved = new GeocodeResponse(false, []);
            if (resolved.Matches.Count > 0 || !numberedStreet) return (resolved, null);
            // A verified OSM building does not require Census coverage. Only
            // fall through to street-name repair when no building candidates exist.
            try
            {
                var building = await places.SearchAddressAsync(house!, fields["street"]!, inCity, inState, ct);
                if (building.Matches.Count > 0) return (building, building.SelectedMatch);
            }
            catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException ||
                ex is OperationCanceledException && !ct.IsCancellationRequested)
            {
                logger.LogWarning("Building lookup unavailable ({FailureType}); trying street lookup", ex.GetType().Name);
            }
            return (resolved, await streets.ResolveAsync(house!, fields["street"]!,
                inCity, inState, fields["crossStreet"], ct));
        }
    }

    private static readonly Regex Repeated = new(@"^([1-9]\d{1,2})\1$", RegexOptions.Compiled);

    /// <summary>"11" for "1111", a house number that may have been said twice to be clear; otherwise null.</summary>
    internal static string? SaidTwice(string house) => Repeated.Match(house.Trim()) is { Success: true } m ? m.Groups[1].Value : null;

    /// <summary>
    /// Whether a match can be what a call on this channel is about: near the channel's town and in the
    /// state looked up. A town just across the border may be looked up in the channel's state
    /// ("Methuen, NH"), so another state is accepted for that same town when it is known to be near.
    /// </summary>
    private bool Plausible(GeocodeMatch match, string city, string state, string homeCity, string homeState)
    {
        var near = gazetteer.IsNear(homeCity, homeState, match.Latitude, match.Longitude);
        if (near == false) return false;
        var parts = match.MatchedAddress.Split(',').Select(p => p.Trim()).ToArray();
        var matchedState = match.State ?? (parts.Length >= 3 ? parts[2] : null);
        if (matchedState is null || Geo.SameState(matchedState, state)) return true;
        return near == true && Geo.Same(match.City ?? parts[1], city);
    }

    private static bool ContainsLocality(string address, string value) =>
        address.Split(',').Skip(1).Any(part =>
            Regex.IsMatch(part, @"\b" + Regex.Escape(value) + @"\b", RegexOptions.IgnoreCase));

    private static readonly HashSet<string> IncidentWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "chest", "pain", "breathing", "difficulty", "problem", "problems", "motor", "vehicle", "collision",
        "accident", "crash", "mva", "mvc", "rollover", "fire", "alarm", "smoke", "detector", "activation",
        "medical", "fall", "sick", "person", "traffic", "stop", "call", "lockout", "odor", "gas", "structure",
        "complaint", "lift", "assist", "injury", "unconscious", "cardiac", "arrest", "seizure", "overdose",
        "a", "an", "the", "of", "for", "with"
    };
    private static readonly Regex RadioUnit = new(
        @"^(?:engine|rescue|medic|ambulance|tower|ladder|truck|squad|car|battalion|chief|unit|forestry|tanker|utility)\s*\d+[a-z]?(?:\s*,\s*.+)?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>A radio unit ("Rescue 2") or an incident description ("Chest pain") is not a place.</summary>
    internal static bool NotAPlace(string name)
    {
        if (RadioUnit.IsMatch(name.Trim())) return true;
        var words = Regex.Matches(name, @"[\p{L}\p{N}]+").Select(m => m.Value).ToArray();
        return words.Length > 0 && words.All(IncidentWords.Contains);
    }

    private static readonly HashSet<string> DanglingWords = new(StringComparer.OrdinalIgnoreCase)
        { "of", "the", "at", "on", "by", "to", "a", "an", "in", "near", "and", "for", "from" };

    /// <summary>"60", "10-1" or "The parking lot of": no street, place or complete phrase.</summary>
    internal static bool NotAnAddress(string address)
    {
        var words = Regex.Matches(address, @"[\p{L}\p{N}]+").Select(m => m.Value).ToArray();
        return words.Length == 0 || !words.Any(w => w.Any(char.IsLetter)) || DanglingWords.Contains(words[^1]);
    }

    internal static bool Mentioned(string name, string text)
    {
        var words = Regex.Matches(name, @"[\p{L}\p{N}]+").Select(m => Regex.Escape(m.Value)).ToArray();
        return words.Length > 0 && Regex.IsMatch(text, @"\b" + string.Join(@"[\W_]+", words) + @"\b",
            RegexOptions.IgnoreCase);
    }

    private static bool MatchesNumberedAddress(string house, string? street, GeocodeMatch match,
        string city, string state, bool uniqueCandidate)
    {
        var parts = match.MatchedAddress.Split(',').Select(p => p.Trim()).ToArray();
        var firstLine = parts[0];
        var parsed = Regex.Match(firstLine, @"^(?<house>\d+[A-Za-z]?(?:-\d+)?)\s+(?<street>.+)$");
        var matchedHouse = match.HouseNumber ?? (parsed.Success ? parsed.Groups["house"].Value : null);
        if (!string.Equals(house.Trim(), matchedHouse?.Trim(), StringComparison.OrdinalIgnoreCase)) return false;
        if (parsed.Success && !string.Equals(house.Trim(), parsed.Groups["house"].Value, StringComparison.OrdinalIgnoreCase)) return false;
        if (string.IsNullOrWhiteSpace(street)) return true;
        var matchedStreet = match.Street ?? (parsed.Success ? parsed.Groups["street"].Value : null);
        if (matchedStreet is null) return false;
        if (StreetGeocoder.SameStreet(street, matchedStreet)) return true;
        if (!uniqueCandidate || !(StreetGeocoder.Similar(street, matchedStreet) ||
            StreetGeocoder.SoundsAlike(street, matchedStreet))) return false;
        // A corrected name/suffix needs a unique provider result in the requested
        // locality, not simply a close string or the model's preferred candidate.
        var matchedCity = match.City ?? (parts.Length >= 3 ? parts[1] : null);
        var matchedState = match.State ?? (parts.Length >= 3 ? parts[2] : null);
        return string.Equals(city.Trim(), matchedCity?.Trim(), StringComparison.OrdinalIgnoreCase) &&
            matchedState is not null && Geo.StateCode(state).Equals(Geo.StateCode(matchedState), StringComparison.OrdinalIgnoreCase);
    }
}
