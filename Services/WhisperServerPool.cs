using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Primitives;

namespace OpenScanner.AIServer.Services;

/// <summary>
/// Manages a set of long-lived <c>whisper-server</c> child processes so models stay
/// resident in memory between requests (no per-clip reload) and multiple clips can be
/// transcribed concurrently. NVIDIA Parakeet models (ids starting <c>parakeet-</c>) run the
/// same way in <c>parakeet-server</c> (native/parakeet-server), which speaks the same
/// /health and /inference interface.
///
/// whisper-server serializes all inference behind a single mutex, so one process == one
/// model, one-at-a-time. To get concurrency and multi-model support we run a small pool
/// of processes per model (each on its own loopback port) and route requests to them.
/// </summary>
public sealed class WhisperServerPool : IHostedService, IDisposable
{
    private readonly ILogger<WhisperServerPool> _logger;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IConfiguration _config;

    private readonly ConcurrentDictionary<string, ModelPool> _pools = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _portLock = new();
    private readonly HashSet<int> _usedPorts = new();
    private readonly RequestQueue _requests;
    private readonly SemaphoreSlim _evictLock = new(1, 1);
    private readonly Lazy<HardwareInfo> _hardwareInfo;
    private readonly CancellationTokenSource _stopping = new();
    private readonly SemaphoreSlim _reconfigureLock = new(1, 1);
    private string _processSettings;
    private IDisposable? _configWatch;
    private volatile bool _disposed;

    public WhisperServerPool(ILogger<WhisperServerPool> logger, IHttpClientFactory httpClientFactory, IConfiguration config,
        RequestQueue requests)
    {
        _requests = requests;
        _logger = logger;
        _httpClientFactory = httpClientFactory;
        _config = config;
        _hardwareInfo = new Lazy<HardwareInfo>(DetectHardware);
        _processSettings = ProcessSettings();
    }

    // ---- Live reconfiguration -----------------------------------------------

    /// <summary>The settings a running process was started with; a change means restarting them.</summary>
    private string ProcessSettings() => string.Join("|", DefaultModel, ModelsDir, WhisperServerBinary,
        ParakeetServerBinary, UseGpu, Threads, InstancesPerModel, MaxResidentModels);

    private void OnConfigurationChanged()
    {
        var current = ProcessSettings();
        if (Interlocked.Exchange(ref _processSettings, current) == current || _disposed) return;
        _ = Task.Run(async () =>
        {
            try { await RestartAllAsync(); }
            catch (Exception ex) when (!_disposed) { _logger.LogError(ex, "Restarting transcription models after a settings change failed"); }
        });
    }

    /// <summary>
    /// Unloads every model once its in-flight requests finish, then loads the default with the
    /// new settings. Requests arriving meanwhile start fresh processes with the new settings.
    /// </summary>
    private async Task RestartAllAsync()
    {
        await _reconfigureLock.WaitAsync(_stopping.Token);
        try
        {
            _logger.LogInformation("Transcription settings changed; restarting loaded models");
            foreach (var pool in _pools.Values.ToArray())
            {
                // Wait for in-flight requests (bounded by the inference timeout) before stopping it.
                var deadline = Environment.TickCount64 + InferenceTimeoutMs + 5000;
                bool marked;
                while (!(marked = pool.TryMarkEvicted()))
                {
                    // Already evicted elsewhere, or stuck busy: leave it to that path / LRU eviction.
                    if (pool.Evicted || Environment.TickCount64 > deadline) break;
                    await Task.Delay(200, _stopping.Token);
                }
                if (!marked) continue;
                _pools.TryRemove(new KeyValuePair<string, ModelPool>(pool.Model, pool));
                await KillPoolAsync(pool);
            }
            if (File.Exists(BinaryFor(DefaultModel)) && DefaultModelExists)
            {
                var instance = await AcquireAsync(DefaultModel, _stopping.Token);
                await ReleaseAsync(instance);
            }
        }
        finally
        {
            _reconfigureLock.Release();
        }
    }

    // ---- Config accessors -------------------------------------------------

    public string ModelsDir => _config["Whisper:ModelsDir"] ?? "/usr/local/share/whisper/models";
    public string WhisperServerBinary => _config["Whisper:WhisperServerBinary"] ?? "/usr/local/bin/whisper-server";
    /// <summary>Defaults to parakeet-server beside whisper-server, where build_whisper.sh puts it.</summary>
    public string ParakeetServerBinary => _config["Whisper:ParakeetServerBinary"] is { Length: > 0 } path ? path
        : Path.Combine(Path.GetDirectoryName(WhisperServerBinary) ?? ".", "parakeet-server");
    public string DefaultModel => _config["Whisper:DefaultModel"] ?? "small.en";
    public string DefaultPrompt => _config["Whisper:DefaultPrompt"] ?? "";
    private int BasePort => _config.GetValue<int?>("Whisper:BasePort") ?? 8100;
    private int InstancesPerModel => Math.Max(1, _config.GetValue<int?>("Whisper:InstancesPerModel") ?? 1);
    private int MaxResidentModels => Math.Max(1, _config.GetValue<int?>("Whisper:MaxResidentModels") ?? 1);
    private int Threads
    {
        get
        {
            var t = _config.GetValue<int?>("Whisper:Threads") ?? 0;
            return t > 0 ? t : Math.Max(1, Environment.ProcessorCount); // 0 => all cores
        }
    }
    private bool UseGpu => _config.GetValue<bool?>("Whisper:UseGpu") ?? true;
    private int StartupTimeoutMs => (_config.GetValue<int?>("Whisper:StartupTimeoutSeconds") ?? 120) * 1000;
    private int InferenceTimeoutMs => (_config.GetValue<int?>("Whisper:TimeoutSeconds") ?? 120) * 1000;

    public HardwareInfo Hardware => _hardwareInfo.Value;

    // ggml model names are simple tokens (e.g. "large-v3-turbo-q5_0", "small.en").
    public static bool IsValidModelName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && Regex.IsMatch(name, "^[A-Za-z0-9._-]+$");

    public string ModelPath(string model) => Path.Combine(ModelsDir, $"ggml-{model}.bin");

    /// <summary>"parakeet" for NVIDIA Parakeet models (ids like parakeet-tdt-0.6b-v3-q8_0), else "whisper".</summary>
    public static string EngineFor(string model) =>
        model.StartsWith("parakeet-", StringComparison.OrdinalIgnoreCase) ? "parakeet" : "whisper";

    public string BinaryFor(string model) => EngineFor(model) == "parakeet" ? ParakeetServerBinary : WhisperServerBinary;

    public bool BinaryExists => File.Exists(WhisperServerBinary);
    public bool ParakeetBinaryExists => File.Exists(ParakeetServerBinary);
    public bool DefaultModelExists => File.Exists(ModelPath(DefaultModel));

    /// <summary>Ready once the default model file and the server binary that runs it are present.</summary>
    public bool IsReady() => File.Exists(BinaryFor(DefaultModel)) && DefaultModelExists;

    /// <summary>Enumerate installed ggml models (filenames like <c>ggml-small.en.bin</c>).</summary>
    public IReadOnlyList<string> GetAvailableModels()
    {
        try
        {
            if (!Directory.Exists(ModelsDir)) return Array.Empty<string>();
            return Directory.EnumerateFiles(ModelsDir, "ggml-*.bin")
                .Select(f => Path.GetFileNameWithoutExtension(f)!)
                .Select(n => n.StartsWith("ggml-", StringComparison.OrdinalIgnoreCase) ? n.Substring(5) : n)
                // whisper-server can't serve the tiny "for-tests-*" fixtures.
                .Where(id => !id.StartsWith("for-tests", StringComparison.OrdinalIgnoreCase))
                // Hide models this machine has no server for (e.g. Parakeet before a rebuild).
                .Where(id => File.Exists(BinaryFor(id)))
                .OrderBy(id => id, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to enumerate models in {Dir}", ModelsDir);
            return Array.Empty<string>();
        }
    }

    public IReadOnlyList<string> LoadedModels() => _pools.Values.Where(p => p.Ready).Select(p => p.Model).ToList();

    // ---- Lifecycle --------------------------------------------------------

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _configWatch = ChangeToken.OnChange(_config.GetReloadToken, OnConfigurationChanged);
        if (!BinaryExists)
            _logger.LogError("whisper-server binary not found at {Path}; Whisper models will fail until configured.", WhisperServerBinary);
        if (!ParakeetBinaryExists)
            _logger.LogWarning("parakeet-server binary not found at {Path}; Parakeet models are unavailable until it is installed.", ParakeetServerBinary);
        if (!File.Exists(BinaryFor(DefaultModel))) return;
        // Pre-warm the default model so the first transmission isn't blocked on a cold load.
        if (DefaultModelExists)
        {
            try
            {
                var instance = await AcquireAsync(DefaultModel, cancellationToken);
                await ReleaseAsync(instance);
            }
            catch (Exception ex) { _logger.LogWarning(ex, "Failed to pre-warm default model '{Model}'", DefaultModel); }
        }
        else
        {
            _logger.LogWarning("Default model file not found at {Path}", ModelPath(DefaultModel));
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Dispose();
        return Task.CompletedTask;
    }

    // ---- Transcription ----------------------------------------------------

    /// <summary>
    /// Transcribes a WAV file. Returns null only for genuinely empty/blank audio.
    /// Throws <see cref="WhisperModelException"/> for an invalid or uninstalled model and
    /// <see cref="WhisperInferenceException"/> when whisper-server fails, so callers can
    /// distinguish a failure from silence.
    /// </summary>
    public async Task<string?> TranscribeAsync(string wavPath, string? model, string? prompt, CancellationToken ct = default)
    {
        var modelName = string.IsNullOrWhiteSpace(model) ? DefaultModel : model!;
        if (!IsValidModelName(modelName))
            throw new WhisperModelException($"Invalid model name '{SafeForLog(modelName)}'.");
        if (!File.Exists(ModelPath(modelName)))
            throw new WhisperModelException($"Model '{modelName}' is not installed.");
        var parakeet = EngineFor(modelName) == "parakeet";
        if (!File.Exists(BinaryFor(modelName)))
            throw new WhisperModelException($"Model '{modelName}' needs {(parakeet ? "parakeet-server" : "whisper-server")}, which is not installed.");

        using var request = _requests.Enter(RequestQueue.Transcription, "transcription", modelName);
        try
        {
            var text = await TranscribeAsync(request, wavPath, modelName, parakeet, prompt, ct);
            request.Succeeded();
            return text;
        }
        catch (Exception ex)
        {
            request.Failed(ex);
            throw;
        }
    }

    private async Task<string?> TranscribeAsync(RequestQueue.Item request, string wavPath, string modelName, bool parakeet,
        string? prompt, CancellationToken ct)
    {
        var instance = await AcquireAsync(modelName, ct);
        try
        {
            request.Assign($"{instance.Port}");
            using var content = new MultipartFormDataContent();
            await using var fs = File.OpenRead(wavPath);
            var fileContent = new StreamContent(fs);
            fileContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("audio/wav");
            content.Add(fileContent, "file", Path.GetFileName(wavPath));
            // Parakeet takes no prompt or decoding options: send only the audio.
            if (!parakeet)
            {
                content.Add(new StringContent("json"), "response_format");
                content.Add(new StringContent("en"), "language");
                content.Add(new StringContent("true"), "no_timestamps");
                content.Add(new StringContent("0.0"), "temperature");
                var effectivePrompt = string.IsNullOrEmpty(prompt) ? DefaultPrompt : prompt;
                if (!string.IsNullOrEmpty(effectivePrompt))
                    content.Add(new StringContent(effectivePrompt), "prompt");
            }

            var client = _httpClientFactory.CreateClient("whisper");
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(InferenceTimeoutMs);

            HttpResponseMessage resp;
            try
            {
                resp = await client.PostAsync($"http://127.0.0.1:{instance.Port}/inference", content, timeoutCts.Token);
            }
            catch (HttpRequestException ex)
            {
                // Usually the child died mid-request; the next acquire will replace it.
                throw new WhisperInferenceException($"whisper-server for '{modelName}' is unreachable: {ex.Message}", ex);
            }
            using (resp)
            {
                if (!resp.IsSuccessStatusCode)
                {
                    var body = await resp.Content.ReadAsStringAsync(timeoutCts.Token);
                    _logger.LogError("Inference failed on {Model} (HTTP {Code}): {Body}", SafeForLog(modelName), (int)resp.StatusCode, body);
                    throw new WhisperInferenceException($"whisper-server returned HTTP {(int)resp.StatusCode}.");
                }

                JsonElement json;
                try { json = await resp.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: timeoutCts.Token); }
                catch (JsonException ex) { throw new WhisperInferenceException("whisper-server returned invalid JSON.", ex); }
                var text = json.ValueKind == JsonValueKind.Object && json.TryGetProperty("text", out var t) &&
                    t.ValueKind == JsonValueKind.String ? t.GetString()?.Trim() : null;

                if (string.IsNullOrEmpty(text)) return null;
                // whisper emits [BLANK_AUDIO] / [ ... ] on silence.
                if (text.StartsWith('[') && text.EndsWith(']')) return null;
                return text;
            }
        }
        finally
        {
            await ReleaseAsync(instance);
        }
    }

    // ---- Instance management ---------------------------------------------

    /// <summary>
    /// Returns a live instance with its in-flight count already incremented. Retries when
    /// the pool was evicted or an instance died between lookup and acquisition.
    /// </summary>
    private async Task<WhisperInstance> AcquireAsync(string model, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var pool = _pools.GetOrAdd(model, m => new ModelPool(m));
            // The load runs on the service lifetime token: a client that gives up during a
            // cold model load stops waiting, but the load completes for the next request.
            await EnsureStartedAsync(pool).WaitAsync(ct);
            if (pool.TryAcquire(out var instance)) return instance;
            if (attempt >= 3)
                throw new WhisperInferenceException($"whisper-server for '{model}' keeps exiting; see service logs.");
            await Task.Delay(100 * (attempt + 1), ct);
        }
    }

    private async Task ReleaseAsync(WhisperInstance instance)
    {
        Interlocked.Decrement(ref instance.InFlight);
        // An eviction may have been deferred while this request was running. Recency is
        // by request start (TryAcquire), so finishing a slow request on an old model
        // doesn't evict a model that was requested more recently.
        try { await EnforceResidentLimitAsync(keep: null); }
        catch (Exception ex) { _logger.LogWarning(ex, "Deferred model eviction failed"); }
    }

    /// <summary>
    /// Returns the pool's start task, (re)starting it when it has never started, failed,
    /// or lost instances to a crash. Dead instances are removed so they are never routed to.
    /// </summary>
    private Task EnsureStartedAsync(ModelPool pool)
    {
        lock (pool.Sync)
        {
            if (pool.Evicted) return Task.CompletedTask; // TryAcquire fails; the caller retries on a fresh pool
            var task = pool.StartTask;
            if (task is { IsCompleted: false }) return task;
            if (task is { IsCompletedSuccessfully: true })
            {
                var dead = pool.Instances.Where(i => i.Process.HasExited).ToArray();
                if (dead.Length == 0) return task;
                foreach (var inst in dead)
                {
                    _logger.LogError("whisper-server '{Model}' on port {Port} exited unexpectedly (exit code {Code}); restarting. Last output:\n{Tail}",
                        pool.Model, inst.Port, SafeExitCode(inst.Process), inst.StderrTail());
                    DisposeInstance(inst);
                }
                pool.Instances = pool.Instances.Except(dead).ToArray();
            }
            pool.StartTask = StartPoolAsync(pool, _stopping.Token);
            return pool.StartTask;
        }
    }

    private async Task StartPoolAsync(ModelPool pool, CancellationToken ct)
    {
        await Task.Yield(); // never run the start inline under pool.Sync
        var modelPath = ModelPath(pool.Model);
        var binary = BinaryFor(pool.Model);
        var missing = InstancesPerModel - pool.Instances.Length;
        var serverName = Path.GetFileName(binary);
        _logger.LogInformation("Starting {Count} {Server} instance(s) for model '{Model}' ({ModelPath})",
            missing, serverName, pool.Model, modelPath);

        // Free GPU memory for this model before launching it. Evicting only after the new
        // model is ready needs memory for both at once, which a small card doesn't have.
        if (missing > 0) await EnforceResidentLimitAsync(keep: pool.Model, makeRoom: true);

        var started = new List<WhisperInstance>();
        try
        {
            for (int i = 0; i < missing; i++)
            {
                var port = AllocatePort();
                var psi = new ProcessStartInfo(binary)
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                psi.ArgumentList.Add("--model"); psi.ArgumentList.Add(modelPath);
                psi.ArgumentList.Add("--host"); psi.ArgumentList.Add("127.0.0.1");
                psi.ArgumentList.Add("--port"); psi.ArgumentList.Add(port.ToString());
                psi.ArgumentList.Add("-t"); psi.ArgumentList.Add(Threads.ToString());
                if (!UseGpu) psi.ArgumentList.Add("-ng");

                Process proc;
                try
                {
                    proc = Process.Start(psi) ?? throw new InvalidOperationException("Process.Start returned null");
                }
                catch (Exception ex)
                {
                    FreePort(port);
                    throw new InvalidOperationException(
                        $"Failed to launch server binary '{binary}': {ex.Message}", ex);
                }

                var instance = new WhisperInstance(proc, port, pool);
                // Capture the child's stderr (bounded) so a failure is diagnosable;
                // drain stdout so the pipe can't fill and block the child.
                proc.ErrorDataReceived += (_, e) => { if (e.Data != null) instance.AppendStderr(e.Data); };
                proc.OutputDataReceived += (_, _) => { };
                proc.BeginErrorReadLine();
                proc.BeginOutputReadLine();
                started.Add(instance);

                await WaitForHealthAsync(instance, ct);
                _logger.LogInformation("{Server} '{Model}' ready on port {Port} (pid {Pid})", serverName, pool.Model, port, proc.Id);
            }
        }
        catch
        {
            // Roll back everything started in this call so we don't leak ports/processes.
            foreach (var inst in started) DisposeInstance(inst);
            throw;
        }

        lock (pool.Sync)
        {
            if (pool.Evicted || _disposed)
            {
                foreach (var inst in started) DisposeInstance(inst);
                return;
            }
            pool.Instances = [.. pool.Instances, .. started];
            pool.Ready = true;
        }
        await EnforceResidentLimitAsync(keep: pool.Model);
    }

    private async Task WaitForHealthAsync(WhisperInstance instance, CancellationToken ct)
    {
        // Dedicated non-logging client so the expected connection-refused churn while the
        // child boots doesn't flood the logs.
        var client = _httpClientFactory.CreateClient("whisper");
        var port = instance.Port;
        var deadline = Environment.TickCount64 + StartupTimeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            ct.ThrowIfCancellationRequested();

            // Fail fast if the child already died (bad/oversized model, OOM, missing CUDA
            // libs, port in use, ...) instead of polling a dead port for the full timeout.
            if (instance.Process.HasExited)
            {
                throw new InvalidOperationException(
                    $"whisper-server exited during startup on port {port} (exit code {instance.Process.ExitCode}). " +
                    $"Last output:\n{instance.StderrTail()}");
            }

            try
            {
                using var resp = await client.GetAsync($"http://127.0.0.1:{port}/health", ct);
                if (resp.IsSuccessStatusCode) return;
            }
            catch (HttpRequestException) { /* connection refused while still booting — expected */ }

            await Task.Delay(500, ct);
        }
        throw new TimeoutException(
            $"whisper-server on port {port} did not become ready within {StartupTimeoutMs / 1000}s. " +
            $"Last output:\n{instance.StderrTail()}");
    }

    /// <summary>
    /// Evicts least-recently-used idle models until at most MaxResidentModels are resident.
    /// With <paramref name="makeRoom"/>, <paramref name="keep"/> is about to load, so it counts
    /// as resident and the others must fit beside it.
    /// </summary>
    private async Task EnforceResidentLimitAsync(string? keep, bool makeRoom = false)
    {
        int Resident() => _pools.Values.Count(p => p.Ready &&
            !(makeRoom && string.Equals(p.Model, keep, StringComparison.OrdinalIgnoreCase))) + (makeRoom ? 1 : 0);
        if (Resident() <= MaxResidentModels) return;
        await _evictLock.WaitAsync();
        try
        {
            while (Resident() > MaxResidentModels)
            {
                // Evict the least-recently-used idle pool that isn't the one being kept.
                // A pool with requests in flight is skipped; ReleaseAsync retries later.
                ModelPool? victim = null;
                foreach (var candidate in _pools.Values
                    .Where(p => p.Ready && !string.Equals(p.Model, keep, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(p => p.LastUsedTicks))
                {
                    if (candidate.TryMarkEvicted()) { victim = candidate; break; }
                }
                if (victim == null) break;
                _pools.TryRemove(new KeyValuePair<string, ModelPool>(victim.Model, victim));
                _logger.LogInformation("Evicting model '{Model}' to stay within {Max} resident models", victim.Model, MaxResidentModels);
                await KillPoolAsync(victim);
            }
        }
        finally
        {
            _evictLock.Release();
        }
    }

    private int AllocatePort()
    {
        lock (_portLock)
        {
            for (int p = BasePort; p < BasePort + 1000; p++)
            {
                if (_usedPorts.Add(p)) return p;
            }
            throw new InvalidOperationException("No free port available for whisper-server");
        }
    }

    private void FreePort(int port)
    {
        lock (_portLock) { _usedPorts.Remove(port); }
    }

    private void DisposeInstance(WhisperInstance inst)
    {
        try { if (!inst.Process.HasExited) inst.Process.Kill(entireProcessTree: true); }
        catch (Exception ex) { _logger.LogWarning(ex, "Failed to kill whisper-server on port {Port}", inst.Port); }
        finally { FreePort(inst.Port); inst.Process.Dispose(); }
    }

    /// <summary>Stops a pool at shutdown without waiting for its processes to exit.</summary>
    private void KillPool(ModelPool pool)
    {
        WhisperInstance[] instances;
        lock (pool.Sync)
        {
            instances = pool.Instances;
            pool.Instances = [];
            pool.Ready = false;
        }
        foreach (var inst in instances) DisposeInstance(inst);
    }

    /// <summary>Stops an evicted pool and waits for its processes to exit, so their GPU memory is free.</summary>
    private async Task KillPoolAsync(ModelPool pool)
    {
        WhisperInstance[] instances;
        lock (pool.Sync)
        {
            instances = pool.Instances;
            pool.Instances = [];
            pool.Ready = false;
        }
        foreach (var inst in instances)
        {
            try
            {
                if (!inst.Process.HasExited)
                {
                    inst.Process.Kill(entireProcessTree: true);
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    await inst.Process.WaitForExitAsync(timeout.Token);
                }
            }
            catch (OperationCanceledException)
            {
                _logger.LogWarning("whisper-server on port {Port} did not exit within 10s of eviction", inst.Port);
            }
            catch (Exception ex) { _logger.LogWarning(ex, "Failed to kill whisper-server on port {Port}", inst.Port); }
            finally { FreePort(inst.Port); inst.Process.Dispose(); }
        }
    }

    private static string SafeExitCode(Process process)
    {
        try { return process.ExitCode.ToString(); } catch { return "unknown"; }
    }

    // ---- Hardware detection (reused by /health) ---------------------------

    private HardwareInfo DetectHardware()
    {
        var info = new HardwareInfo { Cpu = GetCpuName() };

        var nvidia = RunProbe("nvidia-smi", "--query-gpu=name,memory.total --format=csv,noheader,nounits");
        if (!string.IsNullOrEmpty(nvidia))
        {
            var parts = nvidia.Split(',', 2);
            info.Gpu = parts[0].Trim();
            if (parts.Length > 1 && int.TryParse(parts[1].Trim(), out var mb)) info.GpuMemoryMb = mb;
            info.CudaAvailable = true;
            return info;
        }

        // No NVIDIA GPU: whisper.cpp built with GGML_VULKAN runs on AMD and Intel GPUs
        // (e.g. a Steam Deck), so report a Vulkan GPU when one is present.
        if (UseGpu && ParseVulkanGpu(RunProbe("vulkaninfo", "--summary")) is { } vulkanGpu)
        {
            info.Gpu = vulkanGpu;
            info.VulkanAvailable = true;
        }
        return info;
    }

    /// <summary>
    /// First real GPU in <c>vulkaninfo --summary</c> output, skipping software
    /// rasterizers (llvmpipe/lavapipe report <c>PHYSICAL_DEVICE_TYPE_CPU</c>).
    /// </summary>
    internal static string? ParseVulkanGpu(string? summary)
    {
        if (string.IsNullOrEmpty(summary)) return null;
        string? type = null;
        foreach (var raw in summary.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("GPU", StringComparison.Ordinal) && line.EndsWith(':')) { type = null; continue; }
            var eq = line.IndexOf('=');
            if (eq < 0) continue;
            var key = line[..eq].Trim();
            var value = line[(eq + 1)..].Trim();
            if (key == "deviceType") type = value;
            else if (key == "deviceName" && type is not null && !type.EndsWith("_CPU", StringComparison.Ordinal))
                return value;
        }
        return null;
    }

    /// <summary>Run a hardware probe; its trimmed stdout on success, else null.</summary>
    private string? RunProbe(string fileName, string arguments)
    {
        try
        {
            var psi = new ProcessStartInfo(fileName, arguments)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            if (proc == null) return null;
            // Bound the whole probe: a hung driver must not hang /health.
            var stdout = proc.StandardOutput.ReadToEndAsync();
            _ = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(3000) || !stdout.Wait(1000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                _logger.LogWarning("{Probe} did not respond within 3s; ignoring it", fileName);
                return null;
            }
            var output = stdout.Result.Trim();
            return proc.ExitCode == 0 && output.Length > 0 ? output : null;
        }
        catch { return null; /* tool not installed */ }
    }

    private static string GetCpuName()
    {
        try
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                var modelLine = File.ReadLines("/proc/cpuinfo")
                    .FirstOrDefault(l => l.StartsWith("model name", StringComparison.OrdinalIgnoreCase));
                if (modelLine != null)
                {
                    var value = modelLine.Split(':', 2);
                    if (value.Length == 2) return value[1].Trim();
                }
            }
        }
        catch { }
        return RuntimeInformation.ProcessArchitecture.ToString();
    }

    private static string SafeForLog(string? value) =>
        (value ?? string.Empty).Replace("\r", string.Empty).Replace("\n", string.Empty);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _configWatch?.Dispose();
        _stopping.Cancel();
        foreach (var pool in _pools.Values) KillPool(pool);
        _pools.Clear();
        // _stopping is intentionally not disposed: an in-progress load may still observe its token.
    }

    // ---- Nested types -----------------------------------------------------

    private sealed class ModelPool
    {
        public string Model { get; }
        /// <summary>Guards Instances, StartTask, Evicted and in-flight acquisition.</summary>
        public object Sync { get; } = new();
        // Replaced (never mutated) under Sync so readers always see a consistent array.
        public volatile WhisperInstance[] Instances = [];
        public Task? StartTask;
        public volatile bool Ready;
        public bool Evicted;
        private long _lastUsedTicks = DateTime.UtcNow.Ticks;
        private int _rr = -1;

        public ModelPool(string model) => Model = model;

        public long LastUsedTicks => Interlocked.Read(ref _lastUsedTicks);
        public void Touch() => Interlocked.Exchange(ref _lastUsedTicks, DateTime.UtcNow.Ticks);

        /// <summary>Picks a live instance (idle first, else round-robin) and marks it in flight.</summary>
        public bool TryAcquire(out WhisperInstance instance)
        {
            lock (Sync)
            {
                instance = null!;
                if (Evicted) return false;
                var live = Instances.Where(i => !i.Process.HasExited).ToArray();
                if (live.Length == 0 || live.Length < Instances.Length) return false; // let EnsureStarted replace the dead
                instance = live.FirstOrDefault(i => Volatile.Read(ref i.InFlight) == 0)
                    ?? live[(Interlocked.Increment(ref _rr) & int.MaxValue) % live.Length];
                Interlocked.Increment(ref instance.InFlight);
                Touch();
                return true;
            }
        }

        /// <summary>Marks the pool evicted only if no request is using it.</summary>
        public bool TryMarkEvicted()
        {
            lock (Sync)
            {
                if (Evicted || Instances.Any(i => Volatile.Read(ref i.InFlight) > 0)) return false;
                Evicted = true;
                return true;
            }
        }
    }

    private sealed class WhisperInstance
    {
        public Process Process { get; }
        public int Port { get; }
        public ModelPool Owner { get; }
        public int InFlight;

        private readonly object _errLock = new();
        private readonly Queue<string> _stderr = new();

        public WhisperInstance(Process process, int port, ModelPool owner)
        {
            Process = process;
            Port = port;
            Owner = owner;
        }

        // Keep a bounded tail of the child's stderr for diagnostics.
        public void AppendStderr(string line)
        {
            lock (_errLock)
            {
                _stderr.Enqueue(line);
                while (_stderr.Count > 40) _stderr.Dequeue();
            }
        }

        public string StderrTail()
        {
            lock (_errLock) return _stderr.Count == 0 ? "(no output captured)" : string.Join("\n", _stderr);
        }
    }
}

/// <summary>The requested model name is invalid or not installed (client error).</summary>
public sealed class WhisperModelException(string message) : Exception(message);

/// <summary>whisper-server failed or returned an unusable response (upstream error).</summary>
public sealed class WhisperInferenceException(string message, Exception? inner = null) : Exception(message, inner);

public class HardwareInfo
{
    public string Cpu { get; set; } = "Unknown";
    public string? Gpu { get; set; }
    public int? GpuMemoryMb { get; set; }
    public bool CudaAvailable { get; set; }
    public bool VulkanAvailable { get; set; }
    public string AccelerationMode => CudaAvailable ? "GPU (CUDA)" : VulkanAvailable ? "GPU (Vulkan)" : "CPU";
}
