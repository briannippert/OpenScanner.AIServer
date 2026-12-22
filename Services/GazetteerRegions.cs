using System.Text.Json;
using System.Text.RegularExpressions;

namespace OpenScanner.AIServer.Services;

/// <summary>An entry of Geocoding:Regions: a channel that covers several towns, like "Seacoast". They are
/// listed in Towns or, without a list, are those within Miles of Center, less the excluded ones.</summary>
public sealed class RegionSetting
{
    /// <summary>The channel's city in OpenScanner, which arrives here as a request's default city.</summary>
    public string Name { get; set; } = "";
    public string[] Towns { get; set; } = [];
    public string Center { get; set; } = "";
    public string State { get; set; } = "";
    public int Miles { get; set; }
    public string[] Exclude { get; set; } = [];
}

/// <summary>
/// Channels that cover several towns. Their city is not a town, so a call's town has to come from the
/// call: a town it names, or the only one that has its street or business.
/// </summary>
public sealed partial class Gazetteer
{
    /// <summary>Towns is every town in range, before exclusions, so that changing those needs no new search.</summary>
    private sealed record SavedRegion(string Name, string State, string Center, int Miles, Town[] Towns);

    private volatile Dictionary<string, Town[]> regions = [];

    private RegionSetting[] RegionSettings() => config.GetSection("Geocoding:Regions").Get<RegionSetting[]>() ?? [];

    private static string[] SplitTowns(string? city) =>
        Regex.Split(city ?? "", @"[/,;&]").Select(c => c.Trim()).Where(c => c.Length > 0).ToArray();

    /// <summary>The towns of a region or of a combined city ("Chester / Auburn"); null for a single town.</summary>
    public IReadOnlyList<Town>? RegionTowns(string? city, string? state)
    {
        if (!Normalize(city, state, out var name, out var code)) return null;
        if (regions.TryGetValue(Key(name, code), out var members)) return members;
        // Configured, but its towns have not been looked up yet.
        if (RegionSettings().Any(r => Geo.Same(r.Name, name) && Geo.SameState(r.State, code))) return [];
        var parts = SplitTowns(name);
        return parts.Length > 1 ? parts.Select(p => new Town(p, code)).ToArray() : null;
    }

    private static readonly HashSet<string> UnitWords = new(StringComparer.OrdinalIgnoreCase)
        { "engine", "ladder", "tower", "truck", "rescue", "ambulance", "medic", "tanker", "car", "chief", "squad", "forestry", "utility", "command" };

    /// <summary>
    /// The towns a transcript names as a location. "Exeter Road" is a street, "Exeter Hospital" a destination,
    /// and "East Kingston" is not Kingston. A unit's town ("Raymond Engine 2") counts only when no other is named.
    /// </summary>
    public static IReadOnlyList<Town> MentionedTowns(IReadOnlyList<Town> members, string text)
    {
        if (members.Count == 0) return [];
        // Capitalized as written: "Lee" and "Rye" are also ordinary words and parts of names.
        var names = string.Join('|', members.Select(m => m.City).OrderByDescending(c => c.Length).Select(Regex.Escape));
        var found = Regex.Matches(text, $@"(?<![\p{{L}}\p{{N}}])(?<town>{names})(?![\p{{L}}\p{{N}}])(?=(?:\s+(?<next>[\p{{L}}\p{{N}}]+)(?:\s+(?<after>\p{{L}}+))?)?)")
            .Select(m => (Town: members.First(t => t.City == m.Groups["town"].Value), Next: m.Groups["next"].Value, After: m.Groups["after"].Value))
            .Where(m => !StreetGeocoder.IsRoadType(m.Next) && !Geo.Same(m.Next, "Hospital") && !Geo.Same(m.After, "Hospital")).ToList();
        // "Ambulance 2", "A2" and "237" are all ways to name a unit.
        var places = found.Where(m => !UnitWords.Contains(m.Next) && !m.Next.Any(char.IsDigit)).ToList();
        return (places.Count > 0 ? places : found).Select(m => m.Town).Distinct().ToList();
    }

    /// <summary>The one member town a call is about, or null rather than a guess.</summary>
    public Town? ResolveTown(IReadOnlyList<Town> members, string text, string? street, string? place)
    {
        var mentioned = MentionedTowns(members, text);
        if (mentioned.Count == 1) return mentioned[0];
        var candidates = mentioned.Count > 0 ? mentioned : members;
        var lists = candidates.Select(t => (Town: t, Index: TryGet(t.City, t.State))).ToList();
        // "Only this town has it" cannot be known while a town's list is missing.
        if (lists.Any(l => l.Index is null)) return null;
        if (!string.IsNullOrWhiteSpace(street))
        {
            var exact = lists.Where(l => l.Index!.Data.Streets.Any(s =>
                StreetGeocoder.SameStreet(street, s.Name) || StreetGeocoder.CompletesStreetSuffix(street, s.Name))).ToList();
            var found = exact.Count > 0 ? exact : lists.Where(l => l.Index!.FindStreets(street).Count > 0).ToList();
            return found.Count == 1 ? found[0].Town : null;
        }
        if (string.IsNullOrWhiteSpace(place)) return null;
        var having = lists.Where(l => l.Index!.FindPlaces(place).Exact).ToList();
        return having.Count == 1 ? having[0].Town : null;
    }

    private void UseRegions(IEnumerable<SavedRegion> saved) => regions = saved.Select(r =>
        (Key: Key(r.Name, r.State), Towns: Members(r))).DistinctBy(r => r.Key).ToDictionary(r => r.Key, r => r.Towns);

    private Town[] Members(SavedRegion region)
    {
        var setting = RegionSettings().FirstOrDefault(r => Geo.Same(r.Name, region.Name) && Geo.SameState(r.State, region.State));
        return region.Towns.Where(t => setting is null || !setting.Exclude.Any(e => Geo.Same(e, t.City))).ToArray();
    }

    /// <summary>The towns in the same state whose middle is within range of the center town's. Null when there is no such town.</summary>
    private async Task<Town[]?> FindRegionTownsAsync(string center, string code, int miles, CancellationToken ct)
    {
        const string boundary = "rel(area.state)[\"boundary\"=\"administrative\"][\"admin_level\"~\"^[78]$\"]";
        var state = $"[out:json][timeout:120];area[\"ISO3166-2\"=\"US-{code}\"]->.state;";
        var middle = Centers(await QueryAsync($"{state}{boundary}[\"name\"~\"^{Pattern(center)}$\",i];out tags center;", ct));
        if (middle.Count == 0) return null;
        var (_, lat, lon) = middle[0];
        FormattableString around = $"(around:{miles * 1609.344:0},{lat:0.#####},{lon:0.#####})";
        var near = Centers(await QueryAsync($"{state}{boundary}[\"name\"]{FormattableString.Invariant(around)};out tags center;", ct));
        return near.Where(t => Miles(lat, lon, t.Lat, t.Lon) <= miles).Select(t => new Town(t.Name, code))
            .DistinctBy(t => Key(t.City, t.State)).OrderBy(t => t.City).ToArray();
    }

    private static List<(string Name, double Lat, double Lon)> Centers(JsonDocument payload)
    {
        using (payload)
        {
            var found = new List<(string, double, double)>();
            foreach (var element in Elements(payload.RootElement).EnumerateArray())
                if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty("tags", out var tags) &&
                    Geo.Text(tags, "name") is { Length: > 0 and <= 100 } name &&
                    element.TryGetProperty("center", out var center) && Coordinates(center, out var lat, out var lon))
                    found.Add((name, lat, lon));
            return found;
        }
    }

    /// <summary>
    /// Whether a point is within Geocoding:MaxMiles of a street of the town, or of any town of the region.
    /// A county's list covers the whole county. Null when that cannot be told because a list is missing.
    /// </summary>
    public bool? IsNear(string city, string state, double lat, double lon)
    {
        var limit = Math.Clamp(config.GetValue("Geocoding:MaxMiles", 25), 1, 500);
        var members = RegionTowns(city, state) ?? [new Town(city, state)];
        var lists = members.Select(t => TryGet(t.City, t.State)).ToList();
        if (lists.OfType<CityIndex>().Any(l => l.Data.Streets.Any(s => s.Segments.Any(p => Miles(lat, lon, p[4], p[5]) <= limit))))
            return true;
        return lists.Count == 0 || lists.Any(l => l is null || l.Data.Streets.Length == 0) ? null : false;
    }

    private static double Miles(double lat1, double lon1, double lat2, double lon2)
    {
        var a = Math.Pow(Math.Sin(double.DegreesToRadians(lat2 - lat1) / 2), 2) + Math.Cos(double.DegreesToRadians(lat1)) *
            Math.Cos(double.DegreesToRadians(lat2)) * Math.Pow(Math.Sin(double.DegreesToRadians(lon2 - lon1) / 2), 2);
        return 7917.5 * Math.Asin(Math.Sqrt(a));
    }
}
