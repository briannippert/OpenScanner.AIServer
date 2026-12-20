using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace OpenScanner.AIServer.Services;

/// <summary>Snapshot of the updater, as GET /admin/api/update returns it.</summary>
/// <param name="State">idle, checking, available, updating, restarting or failed.</param>
/// <param name="Instance">Changes when the server restarts, so the UI can tell it did.</param>
/// <param name="UpdateAvailable">The latest release is newer than this one and has an artifact for this machine.</param>
/// <param name="Unsupported">Why this server cannot update itself; null when it can.</param>
/// <param name="Error">Why the last check or update failed.</param>
public sealed record UpdateStatus(
    string State, string Instance, string CurrentVersion, string CurrentCommit, string? LatestTag, string? ReleaseUrl,
    bool UpdateAvailable, string? Unsupported, string? Error, string? LastCheckedUtc, IReadOnlyList<string> Log);

/// <summary>
/// Updates the server from the web UI, the way OpenScanner does: compares the running build with
/// the latest GitHub release and, on request, downloads the tarball for this architecture, verifies
/// it against the release's SHA256SUMS and unpacks it.
///
/// OpenScanner runs as root and hands the swap to systemd-run. This service runs as an ordinary
/// user, so it stages the release, marks it ready and exits instead; systemd restarts the unit,
/// whose ExecStartPre (scripts/update_on_start.sh) swaps the release in and rolls it back if it
/// does not stay up. <see cref="ConfirmAsync"/> is the new release's side of that.
/// </summary>
public sealed class UpdateService(IHttpClientFactory httpFactory, IConfiguration config, WhisperServerPool pool,
    IHostApplicationLifetime lifetime, ILogger<UpdateService> logger) : BackgroundService
{
    private const string ChecksumsAsset = "SHA256SUMS";
    /// <summary>Top-level directory inside every release tarball.</summary>
    private const string ArchiveRoot = "openscanner-ai";
    private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(30);
    /// <summary>How long a new release must stay up to count as working.</summary>
    private static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(15);

    private readonly Lock _lock = new();
    private readonly List<string> _log = [];
    private readonly string _instance = Guid.NewGuid().ToString("N");
    private string _state = "idle";
    private string? _error;
    private ReleaseInfo? _latest;
    private string? _lastCheckedUtc;

    private sealed record ReleaseInfo(string Tag, string? Url, IReadOnlyDictionary<string, string> Assets);

    private static string Version => ThisAssembly.AssemblyInformationalVersion;

    private static string? Home
    {
        get
        {
            var home = Environment.GetEnvironmentVariable("OPENSCANNER_AI_HOME");
            return string.IsNullOrWhiteSpace(home) ? null : Path.GetFullPath(home);
        }
    }

    private static string UpdateDir => Path.Combine(Home!, "update");
    private static string StagingDir => Path.Combine(UpdateDir, "staging");
    private static string StateFile => Path.Combine(UpdateDir, "state");
    private static string FailedFile => Path.Combine(UpdateDir, "failed");

    private static string? AssetName => !OperatingSystem.IsLinux() ? null : RuntimeInformation.OSArchitecture switch
    {
        Architecture.X64 => "openscanner-ai-linux-x64.tar.gz",
        Architecture.Arm64 => "openscanner-ai-linux-arm64.tar.gz",
        _ => null,
    };

    private static string? Unsupported =>
        Home is null ? "This server runs from a source checkout, not a release install. Update it with git and rebuild."
        : AssetName is null ? "Releases are only built for 64-bit Linux."
        // Set by the unit that also runs update_on_start.sh; without it nothing would swap the release in.
        : Environment.GetEnvironmentVariable("OPENSCANNER_AI_SELF_UPDATE") != "1"
            ? "The installed service cannot update itself. Re-run the installer once to enable it."
        : null;

    public UpdateStatus GetStatus()
    {
        var version = Version.Split('+', 2);
        lock (_lock)
        {
            return new UpdateStatus(_state, _instance, version[0], version.Length > 1 ? version[1] : "",
                _latest?.Tag, _latest?.Url, Available(_latest), Unsupported, _error, _lastCheckedUtc, [.. _log]);
        }
    }

    private static bool Available(ReleaseInfo? release) =>
        release is not null && IsNewer(Version, release.Tag) && AssetName is { } asset && release.Assets.ContainsKey(asset);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (Unsupported is not null) return;
        await ConfirmAsync(stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            await CheckAsync(stoppingToken);
            await Task.Delay(CheckInterval, stoppingToken);
        }
    }

    /// <summary>
    /// Once this process has stayed up for <see cref="SettleTime"/>, tells update_on_start.sh not to
    /// roll it back. Also picks up the reason when the last update was rolled back.
    /// </summary>
    private async Task ConfirmAsync(CancellationToken ct)
    {
        try
        {
            if (File.Exists(FailedFile))
            {
                var lines = await File.ReadAllLinesAsync(FailedFile, ct);
                lock (_lock)
                {
                    _state = "failed";
                    _error = $"The update to {lines.ElementAtOrDefault(0)?.Split('+')[0]} failed. {lines.ElementAtOrDefault(1)}";
                }
            }
            var started = new TaskCompletionSource();
            await using (lifetime.ApplicationStarted.Register(() => started.TrySetResult()))
                await started.Task.WaitAsync(ct);
            await Task.Delay(SettleTime, ct);
            if (File.Exists(StateFile) && (await File.ReadAllTextAsync(StateFile, ct)).StartsWith("trying", StringComparison.Ordinal))
            {
                File.Delete(StateFile);
                logger.LogInformation("Updated to {Version}", Version);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not read or clear the update state in {Dir}", UpdateDir);
        }
    }

    /// <summary>Asks GitHub for the latest release. A failure is reported in <see cref="UpdateStatus.Error"/>.</summary>
    public async Task<UpdateStatus> CheckAsync(CancellationToken ct)
    {
        string before;
        lock (_lock)
        {
            if (_state is "updating" or "restarting" or "checking") return GetStatus();
            before = _state;
            _state = "checking";
        }
        ReleaseInfo? release = null;
        string? error = null;
        try { release = await FetchLatestAsync(ct); }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Update check failed: {Error}", ex.Message);
            error = $"Update check failed: {ex.Message}";
        }
        finally
        {
            lock (_lock)
            {
                if (release is not null) _latest = release;
                if (!ct.IsCancellationRequested) _lastCheckedUtc = DateTime.UtcNow.ToString("o");
                // Unless an update was started meanwhile.
                if (_state == "checking")
                {
                    // A failed update stays on screen until it is retried.
                    if (before != "failed") _error = error;
                    _state = before == "failed" ? before : Available(_latest) ? "available" : "idle";
                }
            }
        }
        return GetStatus();
    }

    /// <summary>Starts an update in the background; false when one is already running or this server cannot update itself.</summary>
    public bool TryStart()
    {
        if (Unsupported is not null) return false;
        lock (_lock)
        {
            if (_state is "updating" or "restarting") return false;
            _state = "updating";
            _error = null;
            _log.Clear();
        }
        _ = Task.Run(() => RunAsync(lifetime.ApplicationStopping));
        return true;
    }

    private async Task RunAsync(CancellationToken stopping)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            cts.CancelAfter(DownloadTimeout);
            await StageAsync(cts.Token);
        }
        catch (Exception ex)
        {
            TryDeleteStaging();
            var message = ex is OperationCanceledException
                ? stopping.IsCancellationRequested ? "The server was stopped." : $"Timed out after {DownloadTimeout.TotalMinutes:0} minutes."
                : ex.Message;
            lock (_lock)
            {
                _state = "failed";
                _error = $"{message} The running version is unchanged.";
                _log.Add($"ERROR: {_error}");
            }
            logger.LogError(ex, "Update failed");
            return;
        }
        lock (_lock) _state = "restarting";
        Emit("Release verified. Restarting into it…");
        // Let a polling page see "restarting" first. Restart=always brings the unit back.
        await Task.Delay(TimeSpan.FromSeconds(2), CancellationToken.None);
        lifetime.StopApplication();
    }

    private async Task StageAsync(CancellationToken ct)
    {
        // Read the release again, so a stale asset list is never installed.
        Emit("Checking for the latest release…");
        var release = await FetchLatestAsync(ct);
        lock (_lock) _latest = release;
        var asset = AssetName!;
        if (!IsNewer(Version, release.Tag)) throw new InvalidOperationException($"{release.Tag} is not newer than this version.");
        if (!release.Assets.TryGetValue(asset, out var assetUrl))
            throw new InvalidOperationException($"Release {release.Tag} has no {asset}.");
        if (!release.Assets.TryGetValue(ChecksumsAsset, out var sumsUrl))
            throw new InvalidOperationException($"Release {release.Tag} has no {ChecksumsAsset}; refusing to install an unverified download.");
        Emit($"Updating to {release.Tag}…");

        if (Directory.Exists(UpdateDir)) Directory.Delete(UpdateDir, recursive: true);
        Directory.CreateDirectory(StagingDir);
        var archive = Path.Combine(StagingDir, asset);
        var http = httpFactory.CreateClient("downloads");

        Emit($"Downloading {asset}…");
        await DownloadAsync(http, assetUrl, archive, ct);

        Emit("Verifying checksum…");
        var expected = FindChecksum(await http.GetStringAsync(sumsUrl, ct), asset)
            ?? throw new InvalidOperationException($"{ChecksumsAsset} does not list {asset}.");
        string actual;
        await using (var file = File.OpenRead(archive)) actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct));
        if (actual != expected) throw new InvalidOperationException($"Checksum mismatch for {asset} (expected {expected}, got {actual}).");
        Emit($"SHA-256 OK ({actual[..12]}…)");

        Emit("Unpacking…");
        await using (var file = File.OpenRead(archive))
        await using (var gzip = new GZipStream(file, CompressionMode.Decompress))
            await TarFile.ExtractToDirectoryAsync(gzip, StagingDir, overwriteFiles: true, ct);
        File.Delete(archive);

        var app = Path.Combine(StagingDir, ArchiveRoot);
        if (!File.Exists(Path.Combine(app, "server", "OpenScanner.AIServer")))
            throw new InvalidOperationException("The downloaded release is missing expected files.");
        CheckLocalWhisperBuild(app);

        // Last, and in one step: update_on_start.sh swaps the release in when it sees this.
        await File.WriteAllTextAsync(StateFile + ".tmp", "ready\n", ct);
        File.Move(StateFile + ".tmp", StateFile, overwrite: true);
    }

    /// <summary>
    /// A whisper-server built on this machine (always the case with an NVIDIA GPU) is not part of the
    /// release. When the release moves to another whisper.cpp, only the installer can rebuild it.
    /// </summary>
    private void CheckLocalWhisperBuild(string newApp)
    {
        var local = Path.Combine(Home!, "whisper");
        if (!Path.GetFullPath(pool.WhisperServerBinary).StartsWith(local + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return;
        var built = ReadVersion(Path.Combine(local, "VERSION"));
        var bundled = ReadVersion(Path.Combine(newApp, "whisper", "VERSION"));
        if (bundled is not null && built != bundled)
            throw new InvalidOperationException($"This release uses whisper.cpp {bundled}, but the whisper-server built on this machine " +
                $"is {built ?? "an unknown version"}. Re-run the installer to update; it rebuilds whisper-server.");
        static string? ReadVersion(string path) => File.Exists(path) ? File.ReadAllText(path).Trim() : null;
    }

    private async Task DownloadAsync(HttpClient http, string url, string destination, CancellationToken ct)
    {
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        var total = response.Content.Headers.ContentLength;
        await using var source = await response.Content.ReadAsStreamAsync(ct);
        await using var target = File.Create(destination);
        var buffer = new byte[1 << 16];
        long done = 0;
        var nextReport = 10;
        int read;
        while ((read = await source.ReadAsync(buffer, ct)) > 0)
        {
            await target.WriteAsync(buffer.AsMemory(0, read), ct);
            done += read;
            if (total is not > 0) continue;
            var percent = (int)(done * 100 / total.Value);
            if (percent < nextReport) continue;
            Emit($"{percent}% ({done / 1048576} / {total.Value / 1048576} MB)");
            nextReport = percent - percent % 10 + 10;
        }
    }

    private async Task<ReleaseInfo> FetchLatestAsync(CancellationToken ct)
    {
        // Overridable so a fork or a test can point at its own releases. Not editable in the web
        // UI: it decides which program this machine runs.
        var url = config["Update:LatestReleaseUrl"] is { Length: > 0 } configured ? configured
            : "https://api.github.com/repos/briannippert/OpenScanner.AIServer/releases/latest";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        try
        {
            using var response = await httpFactory.CreateClient("downloads").SendAsync(request, timeout.Token);
            if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"GitHub returned {(int)response.StatusCode}.");
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
            var root = json.RootElement;
            var assets = root.GetProperty("assets").EnumerateArray().ToDictionary(
                a => a.GetProperty("name").GetString()!, a => a.GetProperty("browser_download_url").GetString()!);
            return new ReleaseInfo(root.GetProperty("tag_name").GetString()!,
                root.TryGetProperty("html_url", out var page) ? page.GetString() : null, assets);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("GitHub did not answer in time.");
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or ArgumentException)
        {
            throw new InvalidOperationException("GitHub sent an unexpected reply.", ex);
        }
    }

    /// <summary>The digest of a file in sha256sum output ("&lt;hex&gt;  &lt;name&gt;" per line), or null.</summary>
    private static string? FindChecksum(string sums, string fileName) => sums.Split('\n')
        .Select(line => line.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        // sha256sum prefixes the name with '*' in binary mode.
        .Where(parts => parts.Length == 2 && parts[1].TrimStart('*') == fileName)
        .Select(parts => parts[0].ToLowerInvariant()).FirstOrDefault();

    /// <summary>Compares dotted versions, ignoring a leading "v" and any "-prerelease" or "+commit" suffix.</summary>
    private static bool IsNewer(string current, string tag)
    {
        static Version Parse(string v) => System.Version.TryParse(v.TrimStart('v').Split('+', '-')[0], out var parsed) ? parsed : new Version();
        return Parse(tag) > Parse(current);
    }

    private void Emit(string line)
    {
        lock (_lock) _log.Add(line);
        logger.LogInformation("Update: {Line}", line);
    }

    private void TryDeleteStaging()
    {
        try { if (Directory.Exists(StagingDir)) Directory.Delete(StagingDir, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Could not clean up {Dir}: {Error}", StagingDir, ex.Message);
        }
    }
}
