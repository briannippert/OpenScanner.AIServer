using OpenScanner.AIServer.Api;
using Microsoft.OpenApi;
using OpenScanner.AIServer.Services;

var builder = WebApplication.CreateBuilder(args);

// A release install sets OPENSCANNER_AI_HOME (in the systemd unit) to the install
// root. The release itself lives in app/ and is replaced on every update, so
// machine-local settings are read from config/appsettings.json beside it.
// Environment variables and the command line are re-added so they still win.
var installHome = Environment.GetEnvironmentVariable("OPENSCANNER_AI_HOME");
if (!string.IsNullOrWhiteSpace(installHome))
{
    builder.Configuration
        .AddJsonFile(Path.Combine(Path.GetFullPath(installHome), "config", "appsettings.json"),
            optional: true, reloadOnChange: true)
        .AddEnvironmentVariables()
        .AddCommandLine(args);
}
else
{
    // Without an install, the admin UI writes to appsettings.Local.json (git-ignored).
    builder.Configuration
        .AddJsonFile(Path.Combine(builder.Environment.ContentRootPath, SettingsStore.LocalFileName),
            optional: true, reloadOnChange: true)
        .AddEnvironmentVariables()
        .AddCommandLine(args);
}

// Recent log entries for the admin UI's log view.
var logBuffer = new LogBuffer();
builder.Services.AddSingleton(logBuffer);
builder.Logging.AddProvider(new LogBufferProvider(logBuffer));

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "OpenScanner AI Server",
        Version = "v1",
        Description = "Local audio transcription, incident classification, and location lookup."
    });
    options.SupportNonNullableReferenceTypes();
    options.OperationFilter<TranscriptionOperationFilter>();
    options.OperationFilter<TransmissionOperationFilter>();
});
builder.Services.AddHttpClient();
builder.Services.AddHttpClient("address", client => client.Timeout = Timeout.InfiniteTimeSpan);
builder.Services.AddSingleton<AddressExtractor>();
builder.Services.AddSingleton<TransmissionAnalyzer>();
builder.Services.AddSingleton<IncidentSummarizer>();
builder.Services.AddSingleton<RequestQueue>();
builder.Services.AddSingleton<TranscriptCorrector>();
builder.Services.AddSingleton<LocationEnricher>();
builder.Services.AddHttpClient("geocoding", client =>
{
    client.Timeout = Timeout.InfiniteTimeSpan;
    client.DefaultRequestHeaders.UserAgent.ParseAdd("OpenScanner.AIServer/1.0");
}).RemoveAllLoggers();
// One shared per-host rate limit for Census and Photon across every geocoder.
builder.Services.AddSingleton<UpstreamThrottle>();
builder.Services.AddSingleton<AddressGeocoder>();
// Per-city street and business lists, downloaded once and kept on disk.
builder.Services.AddSingleton<Gazetteer>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Gazetteer>());
builder.Services.AddSingleton<GeocodeResolver>();
builder.Services.AddSingleton<PlaceGeocoder>();
builder.Services.AddSingleton<StreetGeocoder>();
// Non-logging client for internal loopback calls to whisper-server: the health
// poll during model startup would otherwise flood the log with expected
// connection-refused messages while the child boots.
builder.Services.AddHttpClient("whisper").RemoveAllLoggers();
builder.Services.AddSingleton<WhisperServerPool>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<WhisperServerPool>());
// Admin UI: settings, model downloads, Ollama pulls and updates.
builder.Services.AddSingleton<SettingsStore>();
builder.Services.AddSingleton<ModelManager>();
builder.Services.AddSingleton<UpdateService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<UpdateService>());
builder.Services.AddHttpClient("downloads", client =>
{
    client.Timeout = Timeout.InfiniteTimeSpan;
    client.DefaultRequestHeaders.UserAgent.ParseAdd("OpenScanner.AIServer/1.0");
}).RemoveAllLoggers();
builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
        policy.AllowAnyOrigin()
              .AllowAnyMethod()
              .AllowAnyHeader());
});

var app = builder.Build();

app.UseDefaultFiles();
// Revalidate the web UI's files, so a browser never runs the old release's script after an update.
app.UseStaticFiles(new StaticFileOptions { OnPrepareResponse = c => c.Context.Response.Headers.CacheControl = "no-cache" });
app.UseCors();
app.UseSwagger();
app.UseSwaggerUI(options => options.SwaggerEndpoint("v1/swagger.json", "OpenScanner API v1"));

app.MapGet("/health", (WhisperServerPool pool, Gazetteer gazetteer, IConfiguration config) =>
{
    var history = TransmissionV2Validation.HistoryLimits(config);
    var ready = pool.IsReady();
    var hw = pool.Hardware;
    return Results.Ok(new
    {
        status = ready ? "ok" : "error",
        version = ThisAssembly.AssemblyInformationalVersion,
        defaultModel = pool.DefaultModel,
        binaryFound = pool.BinaryExists,
        parakeetBinaryFound = pool.ParakeetBinaryExists,
        defaultModelFound = pool.DefaultModelExists,
        loadedModels = pool.LoadedModels(),
        acceleration = hw.AccelerationMode,
        cpu = hw.Cpu,
        gpu = hw.Gpu,
        gpuMemoryMb = hw.GpuMemoryMb,
        gazetteer = gazetteer.Status(),
        maxHistoryCalls = history.Calls,
        maxHistoryCharacters = history.Characters
    });
})
.WithName("GetHealth").WithTags("Server")
.WithSummary("Get Whisper readiness and hardware information")
.Produces<HealthResponse>();

app.MapGet("/models", (WhisperServerPool pool) =>
{
    var models = pool.GetAvailableModels()
        .Select(id => new { id, label = id, engine = WhisperServerPool.EngineFor(id) })
        .ToList();
    return Results.Ok(new { models });
})
.WithName("GetModels").WithTags("Server")
.WithSummary("List installed transcription models (Whisper and Parakeet)")
.Produces<ModelsResponse>();

app.MapPost("/transcribe", async (HttpRequest request, WhisperServerPool pool, TransmissionAnalyzer analyzer, AddressExtractor extractor,
    TranscriptCorrector corrector, ILogger<Program> logger) =>
{
    if (!pool.IsReady())
    {
        return Results.Json(new ApiError("Whisper is not configured. Check binary and model paths."),
            statusCode: 503);
    }

    if (!request.HasFormContentType)
    {
        return Results.BadRequest(new ApiError("Request must be multipart/form-data."));
    }

    var form = await request.ReadFormAsync();
    var file = form.Files.GetFile("file");
    if (file == null || file.Length == 0)
    {
        return Results.BadRequest(new ApiError("No audio file provided. Send as 'file' in multipart form data."));
    }

    var prompt = form.TryGetValue("prompt", out var promptValues) ? promptValues.ToString() : null;
    var model = form.TryGetValue("model", out var modelValues) ? modelValues.ToString() : null;

    var includeMetadata = false;
    if (form.TryGetValue("includeMetadata", out var metadataValue) &&
        !bool.TryParse(metadataValue.ToString(), out includeMetadata))
        return Results.BadRequest(new ApiError("includeMetadata must be true or false."));
    var correct = corrector.Enabled;
    if (form.TryGetValue("correct", out var correctValue) && !bool.TryParse(correctValue.ToString(), out correct))
        return Results.BadRequest(new ApiError("correct must be true or false."));
    DateTimeOffset? recordedAt = null;
    if (form["recordedAt"].ToString() is { Length: > 0 } recordedValue)
    {
        if (!DateTimeOffset.TryParse(recordedValue, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed))
            return Results.BadRequest(new ApiError("recordedAt must be an ISO 8601 date and time."));
        recordedAt = parsed;
    }
    var service = LocationDefaults.NormalizeService(form["service"].ToString());
    if (!LocationDefaults.ValidService(service))
        return Results.BadRequest(new ApiError(LocationDefaults.ServiceError));
    var defaultCity = LocationDefaults.Normalize(form["defaultCity"].ToString());
    var defaultState = LocationDefaults.Normalize(form["defaultState"].ToString());
    if (!LocationDefaults.Valid(defaultCity, defaultState))
        return Results.BadRequest(new ApiError(LocationDefaults.Error));

    // Save uploaded file to temp location (expected: 16 kHz mono WAV from OpenScanner).
    var tempDir = Path.Combine(Path.GetTempPath(), "whisper-server");
    Directory.CreateDirectory(tempDir);
    var ext = Path.GetExtension(file.FileName);
    if (string.IsNullOrEmpty(ext)) ext = ".wav";
    var tempPath = Path.Combine(tempDir, $"{Guid.NewGuid()}{ext}");

    try
    {
        await using (var stream = new FileStream(tempPath, FileMode.Create))
        {
            await file.CopyToAsync(stream);
        }

        logger.LogInformation("Transcribing {FileName} ({Size} bytes, model={Model})",
            file.FileName, file.Length, string.IsNullOrWhiteSpace(model) ? pool.DefaultModel : model);

        var text = await pool.TranscribeAsync(tempPath, model, prompt, request.HttpContext.RequestAborted);
        text ??= "";
        // Correction never fails the request: on a model error the transcript comes back with
        // only the known-fixes list applied, and correctionError says why.
        CorrectionResult? corrected = null;
        if (correct && !string.IsNullOrWhiteSpace(text) && text.Length <= extractor.MaxTextLength)
            corrected = await corrector.CorrectAsync(text, defaultCity, defaultState, request.HttpContext.RequestAborted, recordedAt);
        var rawText = corrected is null ? null : text;
        if (corrected is not null) text = corrected.Text;
        if (!includeMetadata)
            return Results.Ok(new TranscriptionResponse(text, rawText, corrected?.Corrections, corrected?.Error));
        IResult WithMetadata(object? metadata, string? error) => Results.Ok(new TranscriptionWithMetadataResponse(
            text, metadata, error, rawText, corrected?.Corrections, corrected?.Error));
        if (text.Length > extractor.MaxTextLength)
            return WithMetadata(null, $"Transcript exceeds the {extractor.MaxTextLength}-character metadata limit.");
        if (string.IsNullOrWhiteSpace(text))
            return WithMetadata(new EmptyTransmissionResponse(), null);
        try
        {
            object metadata = (object?)await analyzer.AnalyzeAsync(text, service, defaultCity, defaultState,
                request.HttpContext.RequestAborted) ?? new EmptyTransmissionResponse();
            return WithMetadata(metadata, null);
        }
        // Any metadata failure (other than the client going away) must preserve the transcript.
        catch (Exception ex) when (!request.HttpContext.RequestAborted.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Optional transcription metadata failed");
            var error = ex switch
            {
                OperationCanceledException => "Metadata extraction timed out.",
                HttpRequestException => "Metadata model unavailable.",
                System.Text.Json.JsonException => "Metadata model returned invalid or incomplete JSON.",
                _ => "Metadata extraction failed."
            };
            return WithMetadata(null, error);
        }
    }
    catch (WhisperModelException ex)
    {
        return Results.BadRequest(new ApiError(ex.Message));
    }
    catch (WhisperInferenceException ex)
    {
        logger.LogError(ex, "Transcription failed for {FileName}", file.FileName);
        return Results.Json(new ApiError("Transcription failed: " + ex.Message), statusCode: 502);
    }
    catch (OperationCanceledException) when (!request.HttpContext.RequestAborted.IsCancellationRequested)
    {
        logger.LogWarning("Transcription timed out for {FileName}", file.FileName);
        return Results.Json(new ApiError("Transcription timed out."), statusCode: 504);
    }
    catch (OperationCanceledException)
    {
        // Client disconnected; nothing to send.
        return Results.Empty;
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Transcription failed for {FileName}", file.FileName);
        return Results.Json(new ApiError("Transcription failed: " + ex.Message), statusCode: 500);
    }
    finally
    {
        if (File.Exists(tempPath)) File.Delete(tempPath);
    }
})
.WithName("Transcribe").WithTags("Transcription")
.WithSummary("Transcribe a WAV audio upload with optional incident metadata")
.WithDescription("Transcript correction (Correction:Enabled, on by default; send correct=false to skip it) fixes misheard words with the known-fixes list and the LLM; text is then the corrected transcript, with rawText and the list of corrections alongside. Set includeMetadata=true for metadata and location lookup. Optional service is police/fire. defaultCity/defaultState provide request-scoped locality hints; spoken locality takes precedence. The default response remains {text}. Metadata failures preserve the text and return metadata:null with metadataError.")
.Produces<TranscriptionResponse>()
.Produces<ApiError>(400).Produces<ApiError>(500).Produces<ApiError>(502).Produces<ApiError>(503).Produces<ApiError>(504);

app.MapPost("/address", async (AddressRequest request, AddressExtractor extractor, LocationEnricher locations,
    HttpContext context, ILogger<Program> logger) =>
{
    if (string.IsNullOrWhiteSpace(request.Text) || request.Text.Length > extractor.MaxTextLength)
        return Results.BadRequest(new ApiError($"Text is required and must be at most {extractor.MaxTextLength} characters."));
    if (!LocationDefaults.Valid(request.DefaultCity, request.DefaultState))
        return Results.BadRequest(new ApiError(LocationDefaults.Error));
    try
    {
        var fields = await extractor.ExtractAsync(request.Text, context.RequestAborted);
        return Results.Ok(await locations.EnrichAsync(fields, request.Text, context.RequestAborted, request.DefaultCity, request.DefaultState));
    }
    catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
    {
        return Results.Json(new ApiError("Address extraction timed out."), statusCode: 504);
    }
    catch (HttpRequestException ex)
    {
        logger.LogWarning(ex, "Address model unavailable");
        return Results.Json(new ApiError("Address model unavailable. Check Ollama and the configured model."), statusCode: 503);
    }
    catch (System.Text.Json.JsonException ex)
    {
        logger.LogWarning(ex, "Invalid address model response");
        return Results.Json(new ApiError("Address model returned invalid or incomplete JSON."), statusCode: 502);
    }
})
.WithName("ExtractAddress").WithTags("Address")
.WithSummary("Extract and locate an address, business, or landmark from text")
.WithDescription("Send nonblank text of at most 2,000 characters. Missing address fields are null; if no address is found, all fields are null. Extracts business names into placeName. Automatically geocodes street addresses through Census and businesses through a local directory, the city's downloaded OpenStreetMap street and business list, or Photon, using request defaultCity/defaultState or the configured default area and uses the original text locally to resolve ambiguous candidates. The geocode field contains the selected coordinates, or null if unresolved or unavailable.")
.Produces<AddressResponse>()
.Produces<ApiError>(400).Produces<ApiError>(502).Produces<ApiError>(503).Produces<ApiError>(504);

app.MapPost("/transmission", async (TransmissionRequest request, AddressExtractor extractor,
    TransmissionAnalyzer analyzer, HttpContext context, ILogger<Program> logger) =>
{
    if (string.IsNullOrWhiteSpace(request.Text) || request.Text.Length > extractor.MaxTextLength)
        return Results.BadRequest(new ApiError($"Text is required and must be at most {extractor.MaxTextLength} characters."));
    var service = LocationDefaults.NormalizeService(request.Service);
    if (!LocationDefaults.ValidService(service))
        return Results.BadRequest(new ApiError(LocationDefaults.ServiceError));
    if (!LocationDefaults.Valid(request.DefaultCity, request.DefaultState))
        return Results.BadRequest(new ApiError(LocationDefaults.Error));
    try
    {
        var result = await analyzer.AnalyzeAsync(request.Text, service, request.DefaultCity,
            request.DefaultState, context.RequestAborted);
        return result is null ? Results.Ok(new EmptyTransmissionResponse()) : Results.Ok(result);
    }
    catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
    {
        return Results.Json(new ApiError("Transmission extraction timed out."), statusCode: 504);
    }
    catch (HttpRequestException ex)
    {
        logger.LogWarning(ex, "Transmission model unavailable");
        return Results.Json(new ApiError("Transmission model unavailable. Check Ollama and the configured model."), statusCode: 503);
    }
    catch (System.Text.Json.JsonException ex)
    {
        logger.LogWarning(ex, "Invalid transmission model response");
        return Results.Json(new ApiError("Transmission model returned invalid or incomplete JSON."), statusCode: 502);
    }
})
.WithName("ExtractTransmission").WithTags("Transmission")
.WithSummary("Extract incident metadata and location from a radio transmission")
.WithDescription("Returns {} for routine chatter. Substantive transmissions return callType, service, summary, incidentStatus and location (the existing address and geocode fields). Optional service input is police or fire and overrides inference. The supplied channel restricts call types: police uses security_alarm (not alarm/fire/medical/rescue); fire excludes police-only types. Out-of-channel categories become other while summary/location are preserved. Radio addresses using Fire alarm identify dispatch, not an alarm incident. defaultCity/defaultState override configured lookup defaults; spoken locality takes precedence. Unmatched street addresses first try a unique full-address Photon building match, then locality-filtered street-name repair, cross-street proximity checks, and Census revalidation. Street-only locations can return an approximate mapped-street point, and two named streets the corner where they meet. Street and business names are matched against the city's downloaded OpenStreetMap list when available. geocode includes precision (building/address/place/street/intersection) and provider; extracted text is preserved. No incident tracking or grouping is performed. Call types: " + string.Join(", ", AddressExtractor.CallTypes) + ". Police: " + string.Join(", ", AddressExtractor.AllowedCallTypes("police")) + ". Fire: " + string.Join(", ", AddressExtractor.AllowedCallTypes("fire")))
.Produces<TransmissionResponse>()
.Produces<ApiError>(400).Produces<ApiError>(502).Produces<ApiError>(503).Produces<ApiError>(504);

app.MapPost("/v2/transmission", async (TransmissionV2Request request, AddressExtractor extractor,
    TransmissionAnalyzer analyzer, HttpContext context, IConfiguration config, ILogger<Program> logger) =>
{
    if (TransmissionV2Validation.Validate(request, extractor.MaxTextLength, TransmissionV2Validation.HistoryLimits(config),
            out var history) is { } error)
        return Results.BadRequest(new ApiError(error));
    var service = LocationDefaults.NormalizeService(request.Service);
    if (!LocationDefaults.ValidService(service))
        return Results.BadRequest(new ApiError(LocationDefaults.ServiceError));
    if (!LocationDefaults.Valid(request.DefaultCity, request.DefaultState))
        return Results.BadRequest(new ApiError(LocationDefaults.Error));
    try
    {
        var result = await analyzer.AnalyzeWithContextAsync(request.Transmission!, history, service,
            request.DefaultCity, request.DefaultState, context.RequestAborted);
        return result is null ? Results.Ok(new EmptyTransmissionResponse()) : Results.Ok(result);
    }
    catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
    {
        return Results.Json(new ApiError("Transmission extraction timed out."), statusCode: 504);
    }
    catch (HttpRequestException ex)
    {
        logger.LogWarning(ex, "Transmission model unavailable");
        return Results.Json(new ApiError("Transmission model unavailable. Check Ollama and the configured model."), statusCode: 503);
    }
    catch (System.Text.Json.JsonException ex)
    {
        logger.LogWarning(ex, "Invalid transmission model response");
        return Results.Json(new ApiError("Transmission model returned invalid or incomplete JSON."), statusCode: 502);
    }
})
.WithName("ExtractTransmissionV2").WithTags("Transmission")
.WithSummary("Extract incident metadata for the newest transmission using earlier calls as context")
.WithDescription($"Like /transmission, but analyzes transmission.text with earlier same-channel calls in history (by default up to {TransmissionV2Validation.DefaultHistoryCalls} calls with combined text of at most {TransmissionV2Validation.DefaultHistoryCharacters:N0} characters; /health reports the server's limits) and the radio IDs/aliases of each call. Only the newest call is described; routine chatter still returns {{}}. A status update that continues an earlier call (\"Engine 1 on scene\" after Engine 1 was dispatched) inherits that call's type and, when no location is spoken, its location. Field radios (from speakers or speakerChain, consoles excluded) are linking evidence: a confirmed radio heard in both calls supports or makes a link, unless that unit cleared in between or the current call is a new dispatch. relatedCallId is the id of that history call, and locationSource is transmission, history or null. An inherited location is accepted only when it appears in that history call's text. History timestamps may not be later than the current call; history is ordered by timestamp when every call has one, otherwise taken oldest first as given. /transmission is unchanged.")
.Produces<TransmissionV2Response>()
.Produces<ApiError>(400).Produces<ApiError>(502).Produces<ApiError>(503).Produces<ApiError>(504);

app.MapPost("/v2/unit-status", (UnitStatusRequest request, AddressExtractor extractor, Gazetteer gazetteer) =>
{
    var calls = request.Calls ?? [];
    if (calls.Count is 0 or > 500) return Results.BadRequest(new ApiError("calls must contain 1 to 500 transmissions."));
    if (calls.Any(c => c?.Text is null || c.Text.Length > extractor.MaxTextLength || c.Speaker?.Length > 100))
        return Results.BadRequest(new ApiError($"Each call needs text of at most {extractor.MaxTextLength:N0} characters and a speaker of at most 100."));
    if (request.Towns is { Count: > 200 } || request.Towns?.Any(t => string.IsNullOrWhiteSpace(t) || t.Length > 100) == true)
        return Results.BadRequest(new ApiError("towns must be at most 200 names of 1 to 100 characters."));
    var region = gazetteer.RegionTowns(request.DefaultCity, request.DefaultState);
    var towns = (request.Towns ?? []).Concat(region?.Select(t => t.City) ?? [])
        .Where(t => region is not null || !Geo.Same(t, request.DefaultCity ?? "")).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    return Results.Ok(new UnitStatusResponse(calls
        .Select(c => UnitStatusReader.Read(c.Text!, c.Speaker, towns, region is not null)).ToList()));
})
.WithSummary("Read unit statuses from fire and EMS transmissions")
.WithDescription("Reads which unit is dispatched, en_route, on_scene, transporting, at_hospital or available from the wording of up to 500 transmissions, by rule and without the model, so it answers at once. speaker is the name of the only field radio heard, for calls that do not name their unit. A null unit means every unit on the incident (\"all companies available\"). Unclear wording gives no status. towns names other towns whose units may be heard, so \"Windham Engine 3\" is not read as the channel's own Engine 3; on a region's channel only units named with their town are returned.")
.Produces<UnitStatusResponse>().Produces<ApiError>(400);

app.MapPost("/v2/incident/summary", async (IncidentSummaryRequest request, AddressExtractor extractor,
    IncidentSummarizer summarizer, HttpContext context, ILogger<Program> logger) =>
{
    if (IncidentValidation.Validate(request, extractor.MaxTextLength, out var calls) is { } error)
        return Results.BadRequest(new ApiError(error));
    var service = LocationDefaults.NormalizeService(request.Service);
    if (!LocationDefaults.ValidService(service))
        return Results.BadRequest(new ApiError(LocationDefaults.ServiceError));
    try
    {
        return Results.Ok(await summarizer.SummarizeAsync(calls, service, context.RequestAborted));
    }
    catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
    {
        return Results.Json(new ApiError("Incident summary timed out."), statusCode: 504);
    }
    catch (HttpRequestException ex)
    {
        logger.LogWarning(ex, "Incident summary model unavailable");
        return Results.Json(new ApiError("Summary model unavailable. Check Ollama and the configured model."), statusCode: 503);
    }
    catch (System.Text.Json.JsonException ex)
    {
        logger.LogWarning(ex, "Invalid incident summary model response");
        return Results.Json(new ApiError("Summary model returned invalid, incomplete or ungrounded output."), statusCode: 502);
    }
})
.WithName("SummarizeIncident").WithTags("Transmission")
.WithSummary("Summarize all transmissions of one incident")
.WithDescription($"Send 1 to {IncidentValidation.MaxCalls} transmissions of one incident (text at most {IncidentValidation.MaxTotalText:N0} characters in total), each with an id and optionally the timestamp, speaker alias, and the callType, summary, incidentStatus and address an earlier /v2/transmission call returned. The server does not group calls; send the calls the client grouped. Returns a headline, a summary of one to three sentences, a timeline of the transmissions that added information, the units involved, the latest stated incidentStatus, and omitted: how many model statements were dropped as unsupported. Every number and name in the headline, summary and timeline must appear in the transmissions: an ungrounded sentence or timeline entry is dropped, and an ungrounded headline is replaced with the call type and address. status is taken from the supplied incidentStatus values, never from the model.")
.Produces<IncidentSummaryResponse>()
.Produces<ApiError>(400).Produces<ApiError>(502).Produces<ApiError>(503).Produces<ApiError>(504);

app.MapPost("/geocode", async (GeocodeRequest request, GeocodeResolver resolver,
    HttpContext context) =>
{
    if (string.IsNullOrWhiteSpace(request.Address) || request.Address.Length > 500)
        return Results.BadRequest(new ApiError("Address is required and must be at most 500 characters."));
    if (request.Context?.Length > 2000)
        return Results.BadRequest(new ApiError("Context must be at most 2,000 characters."));
    try
    {
        var result = await resolver.ResolveAsync(request.Address, request.Context, context.RequestAborted);
        return Results.Ok(result);
    }
    catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
    {
        return Results.Json(new ApiError("Geocoding timed out."), statusCode: 504);
    }
    catch (HttpRequestException)
    {
        return Results.Json(new ApiError("Geocoding provider unavailable. Try again later."), statusCode: 503);
    }
    catch (System.Text.Json.JsonException)
    {
        return Results.Json(new ApiError("Geocoding provider returned invalid data."), statusCode: 502);
    }
})
.WithName("GeocodeAddress").WithTags("Address")
.WithSummary("Find map coordinates for a US street address")
.WithDescription("Sends the address to the US Census geocoder. Include a house number, street, and city/state or ZIP. Returns all candidate matches and uses the local LLM to select among multiple matches using optional context (up to 2,000 characters). Selection may remain null. Coordinates are estimates, not verified building locations. Intersections are not supported by this provider.")
.Produces<GeocodeResponse>()
.Produces<ApiError>(400).Produces<ApiError>(502).Produces<ApiError>(503).Produces<ApiError>(504);

app.MapAdmin();

app.Run();
