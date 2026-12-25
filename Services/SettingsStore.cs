using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OpenScanner.AIServer.Services;

/// <summary>One setting the admin UI can show. Editable ones are validated by <see cref="SettingsStore"/>.</summary>
public sealed record SettingDefinition(
    string Key, string Group, string Label, string Type, string? Help = null,
    object? Default = null, int? Min = null, int? Max = null, bool Editable = true);

/// <summary>A setting's definition with its effective value, as GET /admin/api/settings returns it.</summary>
public sealed record SettingValue(
    string Key, string Group, string Label, string Type, string? Help, object? Default, int? Min, int? Max,
    bool Editable, JsonNode? Value, string? LockedBy);

public sealed class SettingsValidationException(IReadOnlyDictionary<string, string> errors)
    : Exception("Invalid settings.")
{
    public IReadOnlyDictionary<string, string> Errors { get; } = errors;
}

/// <summary>
/// Reads and writes the machine-local settings file, which is layered over the release's
/// appsettings.json and reloaded on change, so most edits apply without a restart.
///
/// Installed: $OPENSCANNER_AI_HOME/config/appsettings.json (the file the installer writes).
/// Development: appsettings.Local.json in the content root.
///
/// Only the allowlisted <see cref="Definitions"/> can be changed. Binary paths, the models
/// directory and the port are shown but never written here: anyone who reaches the server
/// can use this API, and those values decide which programs run.
/// </summary>
public sealed partial class SettingsStore(IConfiguration config, IHostEnvironment env,
    WhisperServerPool pool, ILogger<SettingsStore> logger)
{
    public const string LocalFileName = "appsettings.Local.json";

    public static readonly IReadOnlyList<SettingDefinition> Definitions =
    [
        // Transcription
        new("Whisper:DefaultModel", "Transcription", "Default model", "model",
            "Used when a request names no model, and loaded at startup. Parakeet models ignore the prompt."),
        new("Whisper:DefaultPrompt", "Transcription", "Default prompt", "text",
            "Vocabulary hint for Whisper models when a request sends no prompt. Parakeet ignores it."),
        new("Whisper:UseGpu", "Transcription", "Use GPU", "bool", Default: true),
        new("Whisper:Threads", "Transcription", "CPU threads", "int", "0 uses every core.", 0, 0, 256),
        new("Whisper:InstancesPerModel", "Transcription", "Instances per model", "int",
            "Processes per loaded model; each holds its own copy of the model in memory.", 1, 1, 16),
        new("Whisper:MaxResidentModels", "Transcription", "Max loaded models", "int",
            "Least recently used models are unloaded beyond this.", 1, 1, 8),
        new("Whisper:TimeoutSeconds", "Transcription", "Inference timeout (s)", "int", Default: 120, Min: 5, Max: 3600),
        new("Whisper:StartupTimeoutSeconds", "Transcription", "Model load timeout (s)", "int", Default: 120, Min: 5, Max: 3600),
        new("Whisper:WhisperServerBinary", "Transcription", "whisper-server binary", "path", Editable: false),
        new("Whisper:ParakeetServerBinary", "Transcription", "parakeet-server binary", "path",
            "Defaults to parakeet-server beside whisper-server.", Editable: false),
        new("Whisper:ModelsDir", "Transcription", "Models directory", "path", Editable: false),
        new("Correction:Enabled", "Transcription", "Correct misheard words", "bool",
            "After transcription, apply the known fixes below, then ask the LLM (the metadata model) to fix misheard " +
            "radio words and street names. Adds about a second per call; the original text is returned as rawText.",
            Default: true),
        new("Correction:KnownFixes", "Transcription", "Known fixes", "fixes",
            "Applied to every transcript before the LLM, matching whole words, ignoring case. The first 20 are also shown to the LLM as examples."),
        new("Correction:TimeoutSeconds", "Transcription", "Correction timeout (s)", "int",
            "On timeout the transcript is returned with only the known fixes applied. Includes waiting for other LLM requests; keep it well under OpenScanner's own 120 s limit.", Default: 60, Min: 1, Max: 300),

        // LLM
        new("Address:OllamaUrl", "LLM", "Ollama URL", "url", Default: "http://127.0.0.1:11434/"),
        new("Address:Model", "LLM", "Metadata model", "ollamaModel",
            "Ollama model for call type, summary and address extraction."),
        new("Address:ContextModel", "LLM", "/v2 model", "ollamaModel",
            "Optional separate model for /v2/transmission; blank uses the metadata model."),
        new("Address:ContextThink", "LLM", "Thinking on /v2", "bool", Default: false),
        new("Address:ThinkTokens", "LLM", "Thinking tokens", "int", Default: 2048, Min: 256, Max: 8192),
        new("Address:ContextWindowTokens", "LLM", "Context window (tokens)", "int", Default: 8192, Min: 4096, Max: 32768),
        new("Address:MaxHistoryCalls", "LLM", "History calls", "int",
            "The most earlier calls a /v2/transmission request may send as context. OpenScanner sends no more than this. More calls help link follow-ups but make each answer slower.",
            Default: 10, Min: 1, Max: 50),
        new("Address:MaxHistoryCharacters", "LLM", "History text (characters)", "int",
            "The most text those calls may carry in all. About 4 characters are a token: keep it well inside the context window.",
            Default: 6000, Min: 1000, Max: 40000),
        new("Address:TimeoutSeconds", "LLM", "Request timeout (s)", "int", Default: 120, Min: 1, Max: 600),
        new("Address:QueueTimeoutSeconds", "LLM", "Queue timeout (s)", "int", Default: 300, Min: 1, Max: 3600),

        // Location
        new("Geocoding:DefaultCity", "Location", "Default city", "string",
            "Used when a transmission names no town."),
        new("Geocoding:DefaultState", "Location", "Default state", "string", "Two-letter code, e.g. NH."),
        new("Geocoding:MaxMiles", "Location", "Farthest location (miles)", "int",
            "Locations farther than this from the channel's town, region or county are left off the map.", Default: 25, Min: 1, Max: 500),
        new("Geocoding:Places", "Location", "Known places", "places",
            "Businesses and landmarks dispatch refers to by name."),
        new("Geocoding:Regions", "Location", "Regions", "regions",
            "For a channel covering many towns. Name is the channel's city in OpenScanner, e.g. Seacoast. List its towns, or leave " +
            "them blank to cover every town in the state within some miles of a center town, except the excluded ones. Save, then " +
            "refresh the street lists below."),
        new("OpenScanner:Url", "Location", "OpenScanner URL", "url",
            "Where Refresh from OpenScanner, below, reads your channels' towns, e.g. http://raspberrypi/."),
        new("Geocoding:Gazetteer:Enabled", "Location", "Street list (OpenStreetMap)", "bool", Default: true),
        new("Geocoding:Gazetteer:RefreshDays", "Location", "Street list refresh (days)", "int", Default: 30, Min: 1, Max: 365),
        new("Geocoding:TimeoutSeconds", "Location", "Geocoder timeout (s)", "int", Default: 30, Min: 1, Max: 300),
    ];

    private static readonly Dictionary<string, SettingDefinition> ByKey =
        Definitions.ToDictionary(d => d.Key, StringComparer.OrdinalIgnoreCase);

    private readonly SemaphoreSlim _writeLock = new(1, 1);

    /// <summary>The file edits are written to.</summary>
    public string LocalPath
    {
        get
        {
            var home = Environment.GetEnvironmentVariable("OPENSCANNER_AI_HOME");
            return string.IsNullOrWhiteSpace(home)
                ? Path.Combine(env.ContentRootPath, LocalFileName)
                : Path.Combine(Path.GetFullPath(home), "config", "appsettings.json");
        }
    }

    /// <summary>The environment variable that overrides a key (e.g. Whisper__UseGpu), if one is set.</summary>
    public static string? EnvironmentOverride(string key)
    {
        var name = key.Replace(":", "__");
        return Environment.GetEnvironmentVariable(name) is null ? null : name;
    }

    public IReadOnlyList<SettingValue> GetAll() => Definitions.Select(d =>
    {
        var lockedBy = EnvironmentOverride(d.Key);
        return new SettingValue(d.Key, d.Group, d.Label, d.Type, d.Help, d.Default, d.Min, d.Max,
            d.Editable && lockedBy is null, Effective(d), lockedBy is null ? null : $"environment variable {lockedBy}");
    }).ToList();

    private JsonNode? Effective(SettingDefinition d)
    {
        if (d.Key == "Whisper:ParakeetServerBinary") return JsonValue.Create(pool.ParakeetServerBinary);
        var section = config.GetSection(d.Key);
        switch (d.Type)
        {
            case "places":
                var places = section.Get<LocalPlace[]>() ?? [];
                return JsonSerializer.SerializeToNode(places, JsonOptions);
            case "regions":
                return JsonSerializer.SerializeToNode(section.Get<RegionSetting[]>() ?? [], JsonOptions);
            case "fixes":
                return JsonSerializer.SerializeToNode(section.Get<KnownFix[]>() ?? [], JsonOptions);
            case "bool":
                return JsonValue.Create(section.Value is null ? d.Default as bool? : bool.TryParse(section.Value, out var b) ? b : null);
            case "int":
                return JsonValue.Create(section.Value is null ? d.Default as int? : int.TryParse(section.Value, out var i) ? i : null);
            default:
                return JsonValue.Create(section.Value ?? d.Default as string);
        }
    }

    /// <summary>
    /// Validates every change, then writes them to the local file in one atomic replace
    /// (keeping the previous file as .prev) and reloads configuration.
    /// A null value removes the local override, reverting to the release default.
    /// </summary>
    public async Task UpdateAsync(IReadOnlyDictionary<string, JsonNode?> changes, CancellationToken ct)
    {
        var errors = new Dictionary<string, string>();
        var normalized = new Dictionary<string, JsonNode?>();
        foreach (var (key, value) in changes)
        {
            if (!ByKey.TryGetValue(key, out var def)) { errors[key] = "Unknown setting."; continue; }
            if (!def.Editable) { errors[key] = "This setting can only be changed by the installer."; continue; }
            if (EnvironmentOverride(def.Key) is { } envName) { errors[key] = $"Set by the environment variable {envName}."; continue; }
            if (value is null) { normalized[def.Key] = null; continue; }
            var error = Validate(def, value, out var clean);
            if (error is not null) errors[key] = error;
            else normalized[def.Key] = clean;
        }
        if (errors.Count > 0) throw new SettingsValidationException(errors);
        if (normalized.Count == 0) return;

        await _writeLock.WaitAsync(ct);
        try
        {
            var path = LocalPath;
            JsonObject root;
            if (File.Exists(path))
            {
                var text = await File.ReadAllTextAsync(path, ct);
                root = (string.IsNullOrWhiteSpace(text) ? new JsonObject() : JsonNode.Parse(text) as JsonObject)
                    ?? throw new InvalidOperationException($"{path} does not contain a JSON object.");
            }
            else root = new JsonObject();

            foreach (var (key, value) in normalized) SetPath(root, key, value);

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".tmp";
            await File.WriteAllTextAsync(temp, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n", ct);
            if (File.Exists(path)) File.Copy(path, path + ".prev", overwrite: true);
            File.Move(temp, path, overwrite: true);
            logger.LogInformation("Settings changed in {Path}: {Keys}", path, string.Join(", ", normalized.Keys));
        }
        finally
        {
            _writeLock.Release();
        }
        // Apply now instead of waiting for the file watcher.
        (config as IConfigurationRoot)?.Reload();
    }

    private string? Validate(SettingDefinition def, JsonNode value, out JsonNode? clean)
    {
        clean = null;
        switch (def.Type)
        {
            case "bool":
                if (value is JsonValue bv && bv.TryGetValue<bool>(out var b)) { clean = b; return null; }
                return "Must be true or false.";
            case "int":
                if (value is not JsonValue iv || !iv.TryGetValue<int>(out var i)) return "Must be a whole number.";
                if (def.Min is { } min && i < min || def.Max is { } max && i > max)
                    return $"Must be between {def.Min} and {def.Max}.";
                clean = i;
                return null;
            case "places":
                return ValidatePlaces(value, out clean);
            case "regions":
                return ValidateRegions(value, out clean);
            case "fixes":
                return ValidateFixes(value, out clean);
        }

        if (value is not JsonValue sv || !sv.TryGetValue<string>(out var s)) return "Must be text.";
        s = s.Trim();
        switch (def.Type)
        {
            case "model":
                if (!WhisperServerPool.IsValidModelName(s)) return "Not a valid model name.";
                if (!pool.GetAvailableModels().Contains(s, StringComparer.OrdinalIgnoreCase))
                    return $"Model '{s}' is not installed (or its server binary is missing).";
                break;
            case "ollamaModel":
                if (s.Length > 0 && (s.Length > 200 || !OllamaModelName().IsMatch(s))) return "Not a valid Ollama model name.";
                if (s.Length == 0 && def.Key == "Address:Model") return "A metadata model is required.";
                break;
            case "url":
                if (s.Length == 0 && def.Key == "OpenScanner:Url") break;
                if (!Uri.TryCreate(s, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                    return "Must be an http:// or https:// URL.";
                if (!s.EndsWith('/')) s += "/";
                break;
            case "text":
                if (s.Length > 4000) return "Must be at most 4000 characters.";
                break;
            default:
                if (def.Key is "Geocoding:DefaultCity" or "Geocoding:DefaultState")
                {
                    if (!LocationDefaults.Valid(s, null)) return LocationDefaults.Error;
                    if (def.Key == "Geocoding:DefaultState" && s.Length > 0 && !Regex.IsMatch(s, "^[A-Za-z]{2}$"))
                        return "Must be a two-letter state code.";
                    if (def.Key == "Geocoding:DefaultState") s = s.ToUpperInvariant();
                }
                else if (s.Length > 500 || s.Any(char.IsControl)) return "Must be at most 500 characters without control characters.";
                break;
        }
        clean = s;
        return null;
    }

    private static string? ValidateFixes(JsonNode value, out JsonNode? clean)
    {
        clean = null;
        if (value is not JsonArray array) return "Must be a list of fixes.";
        if (array.Count > 500) return "At most 500 fixes.";
        KnownFix[] fixes;
        try { fixes = array.Deserialize<KnownFix[]>(JsonOptions) ?? []; }
        catch (JsonException ex) { return "Invalid fix: " + ex.Message; }
        for (var i = 0; i < fixes.Length; i++)
        {
            var f = fixes[i];
            f.From = f.From?.Trim() ?? "";
            f.To = f.To?.Trim() ?? "";
            if (f.From.Length == 0) return $"Fix {i + 1}: \"heard\" is required.";
            if (f.From.Length > 100 || f.To.Length > 100 || f.From.Any(char.IsControl) || f.To.Any(char.IsControl))
                return $"Fix {i + 1}: at most 100 characters without control characters.";
        }
        clean = JsonSerializer.SerializeToNode(fixes, JsonOptions);
        return null;
    }

    private static string? ValidateRegions(JsonNode value, out JsonNode? clean)
    {
        clean = null;
        if (value is not JsonArray array) return "Must be a list of regions.";
        if (array.Count > 20) return "At most 20 regions.";
        RegionSetting[] regions;
        try { regions = array.Deserialize<RegionSetting[]>(JsonOptions) ?? []; }
        catch (JsonException) { return "Each region needs a name, a state, and towns or a whole number of miles around a center town."; }
        for (var i = 0; i < regions.Length; i++)
        {
            var r = regions[i];
            r.Name = r.Name?.Trim() ?? "";
            r.Center = r.Center?.Trim() ?? "";
            r.State = Geo.StateCode(r.State ?? "").ToUpperInvariant();
            r.Exclude = (r.Exclude ?? []).Select(e => e.Trim()).Where(e => e.Length > 0).ToArray();
            r.Towns = (r.Towns ?? []).Select(t => t.Trim()).Where(t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (r.Name.Length == 0) return $"Region {i + 1}: a name is required.";
            if (r.Towns.Length == 0 && r.Center.Length == 0) return $"Region {i + 1}: list its towns, or give a center town and miles.";
            if (r.Towns.Length > 100) return $"Region {i + 1}: at most 100 towns.";
            if (r.Towns.Append(r.Center).Contains(r.Name, StringComparer.OrdinalIgnoreCase))
                return $"Region {i + 1}: the name must differ from its towns' names.";
            if (!Regex.IsMatch(r.State, "^[A-Z]{2}$")) return $"Region {i + 1}: state must be a two-letter code.";
            if (r.Towns.Length == 0 && r.Miles is < 1 or > 60) return $"Region {i + 1}: miles must be between 1 and 60.";
            if (r.Exclude.Concat(r.Towns).Append(r.Name).Append(r.Center).Any(f => f.Length > 100 || f.Any(char.IsControl)))
                return $"Region {i + 1}: names must be at most 100 characters without control characters.";
        }
        if (regions.DistinctBy(r => (r.Name.ToUpperInvariant(), r.State)).Count() < regions.Length) return "Two regions have the same name.";
        clean = JsonSerializer.SerializeToNode(regions, JsonOptions);
        return null;
    }

    private static string? ValidatePlaces(JsonNode value, out JsonNode? clean)
    {
        clean = null;
        if (value is not JsonArray array) return "Must be a list of places.";
        if (array.Count > 500) return "At most 500 places.";
        LocalPlace[] places;
        try { places = array.Deserialize<LocalPlace[]>(JsonOptions) ?? []; }
        catch (JsonException ex) { return "Invalid place: " + ex.Message; }
        for (var i = 0; i < places.Length; i++)
        {
            var p = places[i];
            p.Name = p.Name?.Trim() ?? "";
            p.Address = p.Address?.Trim() ?? "";
            p.City = p.City?.Trim() ?? "";
            p.State = p.State?.Trim().ToUpperInvariant() ?? "";
            p.Aliases = (p.Aliases ?? []).Select(a => a.Trim()).Where(a => a.Length > 0).ToArray();
            if (p.Name.Length == 0 || p.Address.Length == 0) return $"Place {i + 1}: name and address are required.";
            string?[] fields = [p.Name, p.Address, p.City, p.State, p.HouseNumber, p.Street, p.PostalCode, p.Source, .. p.Aliases];
            if (fields.Any(f => f is not null && (f.Length > 300 || f.Any(char.IsControl))))
                return $"Place {i + 1}: fields must be at most 300 characters without control characters.";
        }
        clean = JsonSerializer.SerializeToNode(places, JsonOptions);
        return null;
    }

    private static void SetPath(JsonObject root, string key, JsonNode? value)
    {
        var parts = key.Split(':');
        var node = root;
        for (var i = 0; i < parts.Length - 1; i++)
        {
            if (node[parts[i]] is not JsonObject child)
            {
                if (value is null) return; // nothing to remove
                child = new JsonObject();
                node[parts[i]] = child;
            }
            node = child;
        }
        if (value is null) node.Remove(parts[^1]);
        else node[parts[^1]] = value.DeepClone();
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = null, // appsettings uses PascalCase keys
        PropertyNameCaseInsensitive = true,
    };

    [GeneratedRegex("^[A-Za-z0-9._:/-]+$")]
    private static partial Regex OllamaModelName();
}
