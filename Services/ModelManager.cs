using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;

namespace OpenScanner.AIServer.Services;

/// <summary>
/// A transcription model the admin UI can install. Source "download" fetches Url; "convert"
/// builds the model on this machine from NVIDIA's checkpoint at Url (a Hugging Face repo id)
/// with scripts/convert_parakeet.sh, because no ggml file of it is published.
/// </summary>
public sealed record CatalogModel(string Id, string Engine, int SizeMb, string Note, string Url, string Source = "download");

/// <summary>A download or Ollama pull, polled by the admin UI.</summary>
public sealed class ModelJob
{
    public required string Id { get; init; }
    public required string Kind { get; init; } // "download" or "ollama"
    public required string Model { get; init; }
    public string State { get; set; } = "running"; // running, done, failed, cancelled
    public string? Status { get; set; }
    public long Completed { get; set; }
    public long? Total { get; set; }
    public string? Error { get; set; }
    public DateTimeOffset Started { get; } = DateTimeOffset.Now;
    internal CancellationTokenSource Cancel { get; } = new();
}

/// <summary>
/// Downloads transcription models into the models directory and pulls Ollama models.
/// Downloads come only from <see cref="Catalog"/>, never from a URL a client supplies.
/// </summary>
public sealed class ModelManager(WhisperServerPool pool, IHttpClientFactory httpClientFactory,
    IConfiguration config, IHostEnvironment env, ILogger<ModelManager> logger)
{
    private const string Parakeet = "https://huggingface.co/ggml-org/parakeet-GGUF/resolve/main/";
    private const string Whisper = "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/";

    public static readonly IReadOnlyList<CatalogModel> Catalog =
    [
        new("parakeet-tdt-0.6b-v2-q8_0", "parakeet", 629,
            "Recommended default. English-only, about 3x faster than turbo. Built here from NVIDIA's checkpoint: " +
            "needs python3-venv and ~3.5 GB of downloads, takes about a minute.",
            "nvidia/parakeet-tdt-0.6b-v2", "convert"),
        P("parakeet-tdt-0.6b-v3-q8_0", 638, "Multilingual. Numbers come out as words, and it often skips a transmission's opening words."),
        P("parakeet-tdt-0.6b-v3-f16", 1198, "Multilingual v3, full precision."),
        W("large-v3-turbo-q5_0", 547, "Fast large Whisper; the most accurate on scanner audio in testing."),
        W("large-v3-turbo-q8_0", 833, "Fast large Whisper, higher precision."),
        W("large-v3-turbo", 1549, "Fast large Whisper, full precision."),
        W("large-v3", 2951, "Most accurate Whisper; slow and needs ~4 GB of VRAM."),
        W("large-v3-q5_0", 1031, "Quantized large-v3."),
        W("medium.en", 1462, "English-only medium Whisper."),
        W("small.en", 465, "English-only small Whisper; for CPU-only machines."),
        W("base.en", 141, "English-only; fast on CPU, low accuracy."),
        W("tiny.en", 74, "English-only; testing only."),
    ];

    private static CatalogModel P(string id, int mb, string note) => new(id, "parakeet", mb, note, $"{Parakeet}ggml-{id}.bin");
    private static CatalogModel W(string id, int mb, string note) => new(id, "whisper", mb, note, $"{Whisper}ggml-{id}.bin");

    private readonly ConcurrentDictionary<string, ModelJob> _jobs = new();

    public IReadOnlyList<ModelJob> Jobs() => _jobs.Values.OrderByDescending(j => j.Started).ToList();

    public bool CancelJob(string id)
    {
        if (!_jobs.TryGetValue(id, out var job) || job.State != "running") return false;
        job.Cancel.Cancel();
        return true;
    }

    /// <summary>Starts downloading a catalog model; returns the running job if one already exists.</summary>
    public ModelJob StartDownload(string modelId)
    {
        var entry = Catalog.FirstOrDefault(m => m.Id.Equals(modelId, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"'{modelId}' is not in the model catalog.");
        if (File.Exists(pool.ModelPath(entry.Id))) throw new InvalidOperationException($"'{entry.Id}' is already installed.");
        if (entry.Source == "convert")
        {
            var script = ConvertScript ?? throw new InvalidOperationException("scripts/convert_parakeet.sh is missing from this install.");
            return StartJob("download", entry.Id, job => ConvertAsync(job, entry, script));
        }
        return StartJob("download", entry.Id, job => DownloadAsync(job, entry));
    }

    public ModelJob StartOllamaPull(string model) => StartJob("ollama", model, job => PullAsync(job));

    private ModelJob StartJob(string kind, string model, Func<ModelJob, Task> run)
    {
        var running = _jobs.Values.FirstOrDefault(j => j.Kind == kind && j.State == "running" &&
            j.Model.Equals(model, StringComparison.OrdinalIgnoreCase));
        if (running is not null) return running;

        // Keep the list short: drop finished jobs beyond the 20 newest.
        foreach (var old in _jobs.Values.Where(j => j.State != "running").OrderByDescending(j => j.Started).Skip(20))
            _jobs.TryRemove(old.Id, out _);

        var job = new ModelJob { Id = Guid.NewGuid().ToString("N")[..12], Kind = kind, Model = model };
        _jobs[job.Id] = job;
        _ = Task.Run(async () =>
        {
            try
            {
                await run(job);
                job.State = "done";
                job.Status = "Done";
                logger.LogInformation("{Kind} of {Model} finished", kind, model);
            }
            catch (OperationCanceledException) when (job.Cancel.IsCancellationRequested)
            {
                job.State = "cancelled";
                job.Status = "Cancelled";
            }
            catch (Exception ex)
            {
                job.State = "failed";
                job.Error = ex.Message;
                logger.LogWarning(ex, "{Kind} of {Model} failed", kind, model);
            }
        });
        return job;
    }

    private async Task DownloadAsync(ModelJob job, CatalogModel entry)
    {
        var target = pool.ModelPath(entry.Id);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var partial = target + ".part";
        try
        {
            var client = httpClientFactory.CreateClient("downloads");
            using var response = await client.GetAsync(entry.Url, HttpCompletionOption.ResponseHeadersRead, job.Cancel.Token);
            response.EnsureSuccessStatusCode();
            job.Total = response.Content.Headers.ContentLength;
            job.Status = "Downloading";
            await using (var source = await response.Content.ReadAsStreamAsync(job.Cancel.Token))
            await using (var file = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true))
            {
                var buffer = new byte[1 << 20];
                int read;
                while ((read = await source.ReadAsync(buffer, job.Cancel.Token)) > 0)
                {
                    await file.WriteAsync(buffer.AsMemory(0, read), job.Cancel.Token);
                    job.Completed += read;
                }
            }
            if (job.Total is { } total && job.Completed != total)
                throw new IOException($"Download ended early ({job.Completed} of {total} bytes).");
            // The model only appears under its real name once complete, so a half-downloaded
            // file is never offered or loaded.
            File.Move(partial, target, overwrite: false);
        }
        finally
        {
            if (File.Exists(partial)) File.Delete(partial);
        }
    }

    /// <summary>convert_parakeet.sh: app/scripts in a release, scripts/ in a checkout.</summary>
    private string? ConvertScript => new[]
    {
        Path.Combine(AppContext.BaseDirectory, "..", "scripts", "convert_parakeet.sh"),
        Path.Combine(env.ContentRootPath, "scripts", "convert_parakeet.sh"),
    }.Select(Path.GetFullPath).FirstOrDefault(File.Exists);

    /// <summary>Runs convert_parakeet.sh; its "==> " step lines become the job's status.</summary>
    private async Task ConvertAsync(ModelJob job, CatalogModel entry, string script)
    {
        // build_whisper.sh output: <dir>/bin/whisper-server, <dir>/bin/parakeet-quantize, <dir>/VERSION.
        var whisperDir = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(pool.WhisperServerBinary)))!;
        var psi = new ProcessStartInfo("bash")
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
        };
        foreach (var arg in new[] { script, whisperDir, pool.ModelsDir, entry.Url }) psi.ArgumentList.Add(arg);
        job.Status = "Starting conversion";
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Could not start the conversion.");
        var tail = new Queue<string>();
        void Keep(string line) { lock (tail) { tail.Enqueue(line); while (tail.Count > 20) tail.Dequeue(); } }
        proc.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            Keep(e.Data);
            if (e.Data.StartsWith("==> ")) job.Status = e.Data[4..];
        };
        proc.ErrorDataReceived += (_, e) => { if (e.Data is { Length: > 0 } line && !line.Contains('#')) Keep(line); };
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        try
        {
            await proc.WaitForExitAsync(job.Cancel.Token);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw;
        }
        if (proc.ExitCode != 0)
        {
            string detail;
            lock (tail) detail = string.Join(" | ", tail.TakeLast(3));
            throw new InvalidOperationException($"Conversion failed (exit {proc.ExitCode}): {detail}");
        }
        if (!File.Exists(pool.ModelPath(entry.Id))) throw new InvalidOperationException("Conversion finished without producing the model.");
    }

    private async Task PullAsync(ModelJob job)
    {
        var client = httpClientFactory.CreateClient("downloads");
        var url = new Uri(OllamaBase, "/api/pull");
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(new { model = job.Model, stream = true }) };
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, job.Cancel.Token);
        response.EnsureSuccessStatusCode();
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(job.Cancel.Token));
        while (await reader.ReadLineAsync(job.Cancel.Token) is { } line)
        {
            if (line.Length == 0) continue;
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.TryGetProperty("error", out var error)) throw new InvalidOperationException(error.GetString());
            if (root.TryGetProperty("status", out var status)) job.Status = status.GetString();
            if (root.TryGetProperty("total", out var total) && total.TryGetInt64(out var t)) job.Total = t;
            if (root.TryGetProperty("completed", out var done) && done.TryGetInt64(out var c)) job.Completed = c;
        }
    }

    public Uri OllamaBase => new(config["Address:OllamaUrl"] ?? "http://127.0.0.1:11434/");

    /// <summary>Installed Ollama models and the ones loaded in memory; null when Ollama is unreachable.</summary>
    public async Task<OllamaStatus?> OllamaStatusAsync(CancellationToken ct)
    {
        var client = httpClientFactory.CreateClient("downloads");
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            var tags = await client.GetFromJsonAsync<JsonElement>(new Uri(OllamaBase, "/api/tags"), timeout.Token);
            var ps = await client.GetFromJsonAsync<JsonElement>(new Uri(OllamaBase, "/api/ps"), timeout.Token);
            static IEnumerable<JsonElement> Models(JsonElement e) =>
                e.TryGetProperty("models", out var m) && m.ValueKind == JsonValueKind.Array ? m.EnumerateArray() : [];
            return new OllamaStatus(
                Models(tags).Select(m => new OllamaModel(m.GetProperty("name").GetString() ?? "",
                    m.TryGetProperty("size", out var s) ? s.GetInt64() : 0)).OrderBy(m => m.Name).ToList(),
                Models(ps).Select(m => new OllamaModel(m.GetProperty("name").GetString() ?? "",
                    m.TryGetProperty("size_vram", out var v) ? v.GetInt64() : 0)).ToList());
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or KeyNotFoundException
            or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Deletes an installed transcription model that is neither the default nor loaded.</summary>
    public void DeleteModel(string modelId)
    {
        if (!WhisperServerPool.IsValidModelName(modelId)) throw new ArgumentException("Invalid model name.");
        var path = pool.ModelPath(modelId);
        if (!File.Exists(path)) throw new FileNotFoundException($"'{modelId}' is not installed.");
        if (modelId.Equals(pool.DefaultModel, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The default model can't be deleted; choose another default first.");
        if (pool.LoadedModels().Contains(modelId, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException("The model is loaded; it can be deleted once it has been unloaded.");
        File.Delete(path);
        logger.LogInformation("Deleted model {Model} ({Path})", modelId, path);
    }
}

public sealed record OllamaModel(string Name, long SizeBytes);
public sealed record OllamaStatus(IReadOnlyList<OllamaModel> Installed, IReadOnlyList<OllamaModel> Loaded);
