using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OpenScanner.AIServer.Services;

public sealed record Town(string City, string State);

/// <summary>One scanned town's street list. Status is waiting, loading, ready, notFound or failed.</summary>
public sealed record TownStatus(string City, string State, string Status, int? Streets, int? Places, DateTime? FetchedAt, string? Message);

/// <summary>The towns OpenScanner's channels cover: kept loaded, unlike towns only mentioned in a call.</summary>
public sealed partial class Gazetteer
{
    /// <summary>What towns.json holds: the channels' own towns, and the towns found for each region.</summary>
    private sealed record Coverage(Town[] Towns, SavedRegion[] Regions);

    private const int MaxTowns = 200;
    private const int MaxAttempts = 6;
    /// <summary>A refresh leaves lists this recent alone: OpenStreetMap's shared server is often overloaded.</summary>
    private static readonly TimeSpan RecentEnough = TimeSpan.FromDays(7);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromMinutes(3);

    private readonly Lock townsLock = new();
    private List<TownStatus> towns = [];
    private bool townsRunning;
    private volatile HashSet<string> pinned = [];

    private TimeSpan RetryDelay => TimeSpan.FromSeconds(Math.Clamp(config.GetValue("Geocoding:Gazetteer:RetrySeconds", 10), 1, 180));
    // City files start with a state code, so this name cannot clash with one.
    private string TownsPath => Path.Combine(CacheDir, "towns.json");

    public (bool Running, IReadOnlyList<TownStatus> Towns) TownsStatus()
    {
        lock (townsLock) return (townsRunning, [.. towns]);
    }

    /// <summary>Loads the towns of the last refresh. Only lists that are missing are downloaded.</summary>
    private async Task RestoreTownsAsync()
    {
        try
        {
            if (!File.Exists(TownsPath)) return;
            var saved = JsonSerializer.Deserialize<Coverage>(await File.ReadAllTextAsync(TownsPath, stopping.Token));
            if (saved is not { Towns: not null, Regions: not null }) return;
            UseRegions(saved.Regions);
            StartTowns(saved.Towns, saved.Regions, search: false, TimeSpan.MaxValue);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            logger.LogWarning("Could not read {Path} ({FailureType})", TownsPath, ex.GetType().Name);
        }
    }

    /// <summary>
    /// Asks the configured OpenScanner for its channels' towns, remembers them, and starts downloading
    /// their street lists in the background. Returns false when a refresh is already running.
    /// </summary>
    public async Task<bool> RefreshTownsAsync(CancellationToken ct)
    {
        if (!Enabled) throw new InvalidOperationException("The street list is turned off.");
        lock (townsLock) if (townsRunning) return false;
        var found = await ChannelTownsAsync(ct);
        return StartTowns(found, await SavedRegionsAsync(ct), search: true, RecentEnough);
    }

    private async Task<SavedRegion[]> SavedRegionsAsync(CancellationToken ct)
    {
        try { return JsonSerializer.Deserialize<Coverage>(await File.ReadAllTextAsync(TownsPath, ct))?.Regions ?? []; }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { return []; }
    }

    private async Task SaveCoverageAsync(Coverage coverage, CancellationToken ct)
    {
        try
        {
            Directory.CreateDirectory(CacheDir);
            await File.WriteAllTextAsync(TownsPath + ".tmp", JsonSerializer.Serialize(coverage), ct);
            File.Move(TownsPath + ".tmp", TownsPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Could not save the scanned towns to {Path} ({FailureType})", TownsPath, ex.GetType().Name);
        }
    }

    private async Task<List<Town>> ChannelTownsAsync(CancellationToken ct)
    {
        var url = config["OpenScanner:Url"];
        if (string.IsNullOrWhiteSpace(url)) throw new InvalidOperationException("Enter the OpenScanner URL above and save it first.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            using var client = clients.CreateClient("downloads");
            using var response = await client.GetAsync(new Uri(new Uri(url), "api/channels"), timeout.Token);
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
            var found = new Dictionary<string, Town>();
            var regionNames = RegionSettings().Select(r => Key(r.Name, r.State)).ToHashSet();
            if (json.RootElement.ValueKind != JsonValueKind.Array) throw new JsonException("Not a list of channels.");
            foreach (var channel in json.RootElement.EnumerateArray().Where(c => c.ValueKind == JsonValueKind.Object))
            {
                var state = Geo.Text(channel, "state");
                if (string.IsNullOrWhiteSpace(state)) state = config["Geocoding:DefaultState"] ?? "NH";
                // One channel can serve several towns: "Chester / Auburn".
                foreach (var city in SplitTowns(Geo.Text(channel, "city")))
                    if (Normalize(city, state, out var name, out var code) &&
                        !regionNames.Contains(Key(name, code))) found.TryAdd(Key(name, code), new Town(name, code));
            }
            if (found.Count == 0 && regionNames.Count == 0) throw new InvalidOperationException("No OpenScanner channel has a town set. Set it under each channel's City.");
            return found.Values.OrderBy(t => t.State).ThenBy(t => t.City).Take(MaxTowns).ToList();
        }
        catch (Exception ex) when (ex is HttpRequestException || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw new InvalidOperationException($"Could not read the channels from OpenScanner at {url}: " +
                (ex is HttpRequestException ? ex.Message : "it did not answer in time."), ex);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"{url} did not answer like an OpenScanner server.", ex);
        }
    }

    private bool StartTowns(IReadOnlyList<Town> channelTowns, SavedRegion[] known, bool search, TimeSpan maxAge)
    {
        lock (townsLock)
        {
            if (townsRunning) return false;
            townsRunning = true;
            towns = channelTowns.Select(Waiting).ToList();
        }
        _ = Task.Run(() => LoadTownsAsync(channelTowns, known, search, maxAge));
        return true;
    }

    private static TownStatus Waiting(Town t) => new(t.City, t.State, "waiting", null, null, null, null);

    /// <summary>Finds each region's towns, reusing an earlier search for the same center and distance.</summary>
    private async Task<SavedRegion[]> SearchRegionsAsync(SavedRegion[] known, CancellationToken ct)
    {
        var settings = RegionSettings();
        lock (townsLock) towns.InsertRange(0, settings.Select(r => Waiting(new Town(r.Name, r.State))));
        var found = new List<SavedRegion>();
        foreach (var setting in settings)
        {
            var row = new Town(setting.Name, setting.State);
            var listed = setting.Towns.Length > 0;
            var region = listed ? new SavedRegion(setting.Name, setting.State, "", 0, setting.Towns.Select(t => new Town(t, setting.State)).ToArray())
                : known.FirstOrDefault(k => Geo.Same(k.Name, setting.Name) && k.State == setting.State &&
                Geo.Same(k.Center, setting.Center) && k.Miles == setting.Miles);
            var delay = RetryDelay;
            for (var attempt = 1; region is null; attempt++)
            {
                Report(row, "loading");
                try
                {
                    var members = await FindRegionTownsAsync(setting.Center, setting.State, setting.Miles, ct);
                    if (members is null) { Report(row, "notFound", $"OpenStreetMap has no town named {setting.Center} in {setting.State}."); break; }
                    region = new SavedRegion(setting.Name, setting.State, setting.Center, setting.Miles, members);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    logger.LogWarning("Region {Region}: attempt {Attempt} failed ({Message})", setting.Name, attempt, ex.Message);
                    if (!Transient(ex) || attempt >= MaxAttempts)
                    {
                        Report(row, "failed", Transient(ex) ? Overloaded : ex.Message);
                        break;
                    }
                    Report(row, "waiting", Busy);
                    await Task.Delay(delay, ct);
                    delay = NextDelay(delay);
                }
            }
            if (region is null) continue;
            found.Add(region);
            Report(row, "ready", $"{Members(region).Length} towns" + (listed ? "." : $" within {setting.Miles} miles of {setting.Center}."));
        }
        return [.. found];
    }

    private const string Busy = "OpenStreetMap's server is busy; retrying.";
    private const string Overloaded = "OpenStreetMap's server is overloaded. Try again later.";
    private static TimeSpan NextDelay(TimeSpan delay) => delay * 2 < MaxRetryDelay ? delay * 2 : MaxRetryDelay;

    private async Task LoadTownsAsync(IReadOnlyList<Town> channelTowns, SavedRegion[] known, bool search, TimeSpan maxAge)
    {
        var ct = stopping.Token;
        try
        {
            if (search)
            {
                known = await SearchRegionsAsync(known, ct);
                UseRegions(known);
                await SaveCoverageAsync(new Coverage([.. channelTowns], known), ct);
            }
            var list = channelTowns.Concat(known.SelectMany(Members)).DistinctBy(t => Key(t.City, t.State)).Take(MaxTowns).ToList();
            lock (townsLock) towns.AddRange(list.Skip(channelTowns.Count).Select(Waiting));
            pinned = list.Select(t => Key(t.City, t.State)).ToHashSet();
            // What is already on disk first, so every town is usable while the rest download.
            var queue = new Queue<(Town Town, int Attempt)>();
            foreach (var town in list)
            {
                var entry = entries.GetOrAdd(Key(town.City, town.State), _ => new Entry());
                await ReadSavedAsync(entry, town.City, town.State, ct);
                if (entry.Index is { } index && DateTime.UtcNow - index.Data.FetchedAtUtc <= maxAge) Report(town, "ready");
                else
                {
                    // Keep a call that needs this town from downloading it as well.
                    lock (entry) entry.NextAttemptUtc = DateTime.UtcNow + RetryAfterFailure;
                    queue.Enqueue((town, 1));
                }
            }
            var delay = RetryDelay;
            while (queue.TryDequeue(out var next))
            {
                var (town, attempt) = next;
                var entry = entries.GetOrAdd(Key(town.City, town.State), _ => new Entry());
                Report(town, "loading");
                try
                {
                    var found = await FetchAsync(entry, town.City, town.State, ct);
                    Report(town, found ? "ready" : "notFound", found ? null : "OpenStreetMap has no town with this name.");
                    if (!found) lock (entry) entry.NextAttemptUtc = DateTime.UtcNow + RetryAfterNotFound;
                    delay = RetryDelay;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    logger.LogWarning("Street list for {City}, {State}: attempt {Attempt} failed ({Message})", town.City, town.State, attempt, ex.Message);
                    if (!Transient(ex) || attempt >= MaxAttempts)
                    {
                        Report(town, "failed", Transient(ex) ? Overloaded : ex.Message);
                        continue;
                    }
                    // The server's own advice when overloaded: wait, retry, and double the wait each time.
                    Report(town, "waiting", Busy);
                    queue.Enqueue((town, attempt + 1));
                    await Task.Delay(delay, ct);
                    delay = NextDelay(delay);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { logger.LogError(ex, "Refreshing the street lists failed"); }
        finally
        {
            lock (townsLock) townsRunning = false;
        }
    }

    private static bool Transient(Exception ex) => ex is OperationCanceledException or JsonException or IOException ||
        ex is HttpRequestException http && http.StatusCode is null or HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError;

    private void Report(Town town, string status, string? message = null)
    {
        var data = entries.TryGetValue(Key(town.City, town.State), out var entry) ? entry.Index?.Data : null;
        lock (townsLock)
        {
            var i = towns.FindIndex(t => t.City == town.City && t.State == town.State);
            if (i >= 0)
                towns[i] = new TownStatus(town.City, town.State, status, data?.Streets.Length, data?.Places.Length, data?.FetchedAtUtc, message);
        }
    }
}
