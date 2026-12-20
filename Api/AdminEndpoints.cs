using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using OpenScanner.AIServer.Services;

namespace OpenScanner.AIServer.Api;

/// <summary>
/// The admin UI's API (/admin/api). There is no login: like the rest of the API it trusts
/// the network. Two guards keep it from being driven by other web pages in a user's
/// browser: requests from another origin are refused, and the routes send no CORS headers.
/// What it can change is limited to <see cref="SettingsStore.Definitions"/>; binary paths,
/// the models directory and the port stay with the installer.
/// </summary>
public static partial class AdminEndpoints
{
    public static void MapAdmin(this WebApplication app)
    {
        app.MapGet("/", () => Results.Redirect("/admin/")).ExcludeFromDescription();

        var api = app.MapGroup("/admin/api")
            .ExcludeFromDescription()
            .WithMetadata(new Microsoft.AspNetCore.Cors.DisableCorsAttribute())
            .AddEndpointFilter(async (context, next) =>
            {
                var request = context.HttpContext.Request;
                var origin = request.Headers.Origin.ToString();
                if (origin.Length > 0 && (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) ||
                    !string.Equals(uri.Authority, request.Host.Value, StringComparison.OrdinalIgnoreCase)))
                    return Results.Json(new ApiError("Cross-origin requests to the admin API are not allowed."), statusCode: 403);
                return await next(context);
            });

        api.MapGet("/settings", (SettingsStore store) => Results.Ok(new
        {
            file = store.LocalPath,
            settings = store.GetAll(),
        }));

        api.MapPut("/settings", async (JsonObject body, SettingsStore store, CancellationToken ct) =>
        {
            if (body["values"] is not JsonObject values) return Results.BadRequest(new ApiError("Send {\"values\": {...}}."));
            try
            {
                await store.UpdateAsync(values.ToDictionary(kv => kv.Key, kv => kv.Value), ct);
            }
            catch (SettingsValidationException ex)
            {
                return Results.Json(new { error = "Some settings are invalid.", errors = ex.Errors }, statusCode: 400);
            }
            return Results.Ok(new { file = store.LocalPath, settings = store.GetAll() });
        });

        api.MapGet("/queue", (RequestQueue requests) => Results.Ok(new
        {
            transcription = requests.Current(RequestQueue.Transcription),
            llm = requests.Current(RequestQueue.Llm),
            recent = requests.Recent(),
        }));

        api.MapGet("/status", async (WhisperServerPool pool, ModelManager models, Gazetteer gazetteer, CancellationToken ct) =>
        {
            var hw = pool.Hardware;
            var gpu = await GpuProbe.QueryAsync(ct);
            return Results.Ok(new
            {
                version = ThisAssembly.AssemblyInformationalVersion,
                uptimeSeconds = (long)(DateTime.Now - Process.GetCurrentProcess().StartTime).TotalSeconds,
                transcription = new
                {
                    ready = pool.IsReady(),
                    defaultModel = pool.DefaultModel,
                    defaultEngine = WhisperServerPool.EngineFor(pool.DefaultModel),
                    defaultModelFound = pool.DefaultModelExists,
                    whisperBinaryFound = pool.BinaryExists,
                    parakeetBinaryFound = pool.ParakeetBinaryExists,
                    loadedModels = pool.LoadedModels(),
                },
                hardware = new { cpu = hw.Cpu, acceleration = hw.AccelerationMode, gpu = hw.Gpu },
                gpuMemory = gpu,
                ollama = new { url = models.OllamaBase.ToString(), status = await models.OllamaStatusAsync(ct) },
                gazetteer = gazetteer.Status(),
            });
        });

        api.MapGet("/models", async (WhisperServerPool pool, ModelManager models, CancellationToken ct) =>
        {
            var loaded = pool.LoadedModels();
            var installed = pool.GetAvailableModels().Select(id => new
            {
                id,
                engine = WhisperServerPool.EngineFor(id),
                sizeBytes = ModelSize(pool.ModelPath(id)),
                isDefault = id.Equals(pool.DefaultModel, StringComparison.OrdinalIgnoreCase),
                loaded = loaded.Contains(id, StringComparer.OrdinalIgnoreCase),
            }).ToList();
            return Results.Ok(new
            {
                installed,
                catalog = ModelManager.Catalog.Select(m => new
                {
                    m.Id, m.Engine, m.SizeMb, m.Note, m.Source,
                    installed = File.Exists(pool.ModelPath(m.Id)),
                    serverAvailable = File.Exists(pool.BinaryFor(m.Id)),
                }),
                jobs = models.Jobs(),
                ollama = await models.OllamaStatusAsync(ct),
            });
        });

        api.MapPost("/models/download", (ModelIdRequest body, ModelManager models) =>
        {
            try { return Results.Ok(models.StartDownload(body.Id ?? "")); }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return Results.BadRequest(new ApiError(ex.Message));
            }
        });

        api.MapDelete("/models/{id}", (string id, ModelManager models) =>
        {
            try { models.DeleteModel(id); return Results.NoContent(); }
            catch (FileNotFoundException ex) { return Results.NotFound(new ApiError(ex.Message)); }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return Results.BadRequest(new ApiError(ex.Message));
            }
        });

        api.MapPost("/ollama/pull", (ModelIdRequest body, ModelManager models) =>
        {
            var name = body.Id?.Trim() ?? "";
            if (name.Length is 0 or > 200 || !OllamaModelName().IsMatch(name))
                return Results.BadRequest(new ApiError("Not a valid Ollama model name."));
            return Results.Ok(models.StartOllamaPull(name));
        });

        api.MapPost("/jobs/{id}/cancel", (string id, ModelManager models) =>
            models.CancelJob(id) ? Results.NoContent() : Results.NotFound(new ApiError("No running job with that id.")));

        api.MapPost("/test-transcribe", async (HttpRequest request, WhisperServerPool pool, TranscriptCorrector corrector,
            ILogger<WhisperServerPool> logger) =>
        {
            if (!request.HasFormContentType) return Results.BadRequest(new ApiError("Request must be multipart/form-data."));
            var form = await request.ReadFormAsync();
            var file = form.Files.GetFile("file");
            if (file is null || file.Length == 0) return Results.BadRequest(new ApiError("No audio file provided."));
            var requested = form["models"].Where(m => !string.IsNullOrWhiteSpace(m)).Select(m => m!.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (requested.Count == 0) requested.Add(pool.DefaultModel);
            if (requested.Count > 2) return Results.BadRequest(new ApiError("Compare at most two models at a time."));
            var prompt = form["prompt"].ToString();

            var tempDir = Path.Combine(Path.GetTempPath(), "whisper-server");
            Directory.CreateDirectory(tempDir);
            var ext = Path.GetExtension(file.FileName);
            var tempPath = Path.Combine(tempDir, $"{Guid.NewGuid()}{(Regex.IsMatch(ext, "^\\.[A-Za-z0-9]{1,5}$") ? ext : ".wav")}");
            try
            {
                await using (var stream = new FileStream(tempPath, FileMode.Create)) await file.CopyToAsync(stream);
                var results = new List<object>();
                // One model at a time: with one resident model, the second load evicts the first.
                foreach (var model in requested)
                {
                    var sw = Stopwatch.StartNew();
                    try
                    {
                        var raw = await pool.TranscribeAsync(tempPath, model, string.IsNullOrWhiteSpace(prompt) ? null : prompt,
                            request.HttpContext.RequestAborted) ?? "";
                        var ms = sw.ElapsedMilliseconds;
                        // Shown the way /transcribe returns it, with the speech model's own text alongside.
                        CorrectionResult? corrected = corrector.Enabled && raw.Trim().Length > 0
                            ? await corrector.CorrectAsync(raw, null, null, request.HttpContext.RequestAborted) : null;
                        results.Add(new
                        {
                            model, engine = WhisperServerPool.EngineFor(model), text = corrected?.Text ?? raw, ms,
                            rawText = corrected is null ? null : raw, corrections = corrected?.Corrections,
                            correctionMs = corrected is null ? (long?)null : sw.ElapsedMilliseconds - ms,
                            correctionError = corrected?.Error, error = (string?)null,
                        });
                    }
                    catch (Exception ex) when (ex is WhisperModelException or WhisperInferenceException or InvalidOperationException
                        or TimeoutException || ex is OperationCanceledException && !request.HttpContext.RequestAborted.IsCancellationRequested)
                    {
                        logger.LogWarning(ex, "Test transcription with {Model} failed", model);
                        results.Add(new { model, engine = WhisperServerPool.EngineFor(model), text = "", ms = sw.ElapsedMilliseconds, error = (string?)ex.Message });
                    }
                }
                return Results.Ok(new { results });
            }
            finally
            {
                if (File.Exists(tempPath)) File.Delete(tempPath);
            }
        }).DisableAntiforgery();

        api.MapGet("/gazetteer", (Gazetteer gazetteer) => Results.Ok(Towns(gazetteer)));

        api.MapPost("/gazetteer/refresh", async (Gazetteer gazetteer, CancellationToken ct) =>
        {
            try
            {
                return await gazetteer.RefreshTownsAsync(ct) ? Results.Accepted(value: Towns(gazetteer))
                    : Results.Conflict(new ApiError("The street lists are already being refreshed."));
            }
            catch (InvalidOperationException ex) { return Results.BadRequest(new ApiError(ex.Message)); }
        });

        api.MapGet("/update", (UpdateService updates) => Results.Ok(updates.GetStatus()));

        api.MapPost("/update/check", async (UpdateService updates, CancellationToken ct) => Results.Ok(await updates.CheckAsync(ct)));

        api.MapPost("/update/start", (UpdateService updates, ModelManager models) =>
        {
            if (updates.GetStatus().Unsupported is { } reason) return Results.BadRequest(new ApiError(reason));
            // The restart would cut them off.
            if (models.Jobs().Any(j => j.State == "running"))
                return Results.Conflict(new ApiError("A model download is running. Wait for it to finish or cancel it first."));
            return updates.TryStart() ? Results.Accepted(value: updates.GetStatus())
                : Results.Conflict(new ApiError("An update is already in progress."));
        });

        api.MapGet("/logs", (LogBuffer logs, long? after, string? level, int? limit) =>
        {
            var min = Enum.TryParse<LogLevel>(level, ignoreCase: true, out var l) ? l : LogLevel.Information;
            return Results.Ok(new { entries = logs.Get(after ?? 0, min, Math.Clamp(limit ?? 500, 1, LogBuffer.Capacity)) });
        });
    }

    private static object Towns(Gazetteer gazetteer)
    {
        var (running, towns) = gazetteer.TownsStatus();
        return new { running, towns };
    }

    public sealed record ModelIdRequest(string? Id);

    /// <summary>A model file's size, following a symlink to the model it points at.</summary>
    private static long ModelSize(string path)
    {
        var info = new FileInfo(path);
        return (info.LinkTarget is not null ? info.ResolveLinkTarget(returnFinalTarget: true) as FileInfo : null)?.Length ?? info.Length;
    }

    [GeneratedRegex("^[A-Za-z0-9._:/-]+$")]
    private static partial Regex OllamaModelName();
}

/// <summary>Current GPU memory use from nvidia-smi; null without an NVIDIA GPU.</summary>
public static class GpuProbe
{
    public sealed record GpuMemory(int UsedMb, int TotalMb, int UtilizationPercent);

    public static async Task<GpuMemory?> QueryAsync(CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo("nvidia-smi",
                "--query-gpu=memory.used,memory.total,utilization.gpu --format=csv,noheader,nounits")
            {
                RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
            };
            using var proc = Process.Start(psi);
            if (proc is null) return null;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            var output = await proc.StandardOutput.ReadToEndAsync(timeout.Token);
            await proc.WaitForExitAsync(timeout.Token);
            if (proc.ExitCode != 0) return null;
            var parts = output.Split('\n', 2)[0].Split(',').Select(p => p.Trim()).ToArray();
            return parts.Length == 3 && int.TryParse(parts[0], out var used) && int.TryParse(parts[1], out var total)
                && int.TryParse(parts[2], out var util) ? new GpuMemory(used, total, util) : null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or OperationCanceledException or InvalidOperationException)
        {
            return null;
        }
    }
}
