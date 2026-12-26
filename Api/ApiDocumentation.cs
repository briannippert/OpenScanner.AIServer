using System.Text.Json.Serialization;
using Microsoft.OpenApi;
using OpenScanner.AIServer.Services;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace OpenScanner.AIServer.Api;

public sealed record ApiError(string Error);
/// <summary>
/// With transcript correction on, text is the corrected transcript; rawText is what the speech
/// model heard, corrections lists each change, and correctionError says why the model's
/// corrections are missing (the known-fixes list still applies). Those fields are omitted when
/// correction is off.
/// </summary>
public sealed record TranscriptionResponse(string Text,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RawText = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<TranscriptCorrection>? Corrections = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CorrectionError = null);
public sealed record TranscriptionWithMetadataResponse(string Text, object? Metadata, string? MetadataError,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RawText = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<TranscriptCorrection>? Corrections = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CorrectionError = null);
/// <summary>An installed model; engine is "whisper" or "parakeet" (Parakeet ignores the prompt).</summary>
public sealed record ModelInfo(string Id, string Label, string Engine);
public sealed record ModelsResponse(IReadOnlyList<ModelInfo> Models);
public sealed record HealthResponse(string Status, string Version, string DefaultModel, bool BinaryFound,
    bool ParakeetBinaryFound, bool DefaultModelFound, IReadOnlyList<string> LoadedModels, string Acceleration,
    string Cpu, string? Gpu, int? GpuMemoryMb, IReadOnlyList<GazetteerCity> Gazetteer,
    int MaxHistoryCalls, int MaxHistoryCharacters);
public sealed record AddressResponse(string? Address, string? HouseNumber, string? Street,
    string? Unit, string? City, string? State, string? PostalCode, string? Country, string? CrossStreet,
    GeocodeMatch? Geocode, string? PlaceName);

public sealed record TransmissionRequest(string? Text, string? Service = null,
    string? DefaultCity = null, string? DefaultState = null);
public sealed record TransmissionResponse(string CallType, string? Service, string Summary,
    string? IncidentStatus, AddressResponse Location);
public sealed record EmptyTransmissionResponse;

/// <summary>
/// One radio heard in a call, in key-up order: its ID, its SRC alias, and whether it is a
/// dispatch console (null lets the server decide).
/// </summary>
public sealed record Speaker(long? Id, string? Alias = null, bool? Console = null);
/// <summary>The newest call, analyzed by <c>/v2/transmission</c>.</summary>
public sealed record TransmissionCall(string? Text, string? Timestamp = null, long? SourceId = null,
    string? SourceAlias = null, long? TalkgroupId = null, string? TalkgroupAlias = null, string? SpeakerChain = null,
    IReadOnlyList<Speaker>? Speakers = null);
/// <summary>An earlier call on the same channel, given as context. CallType/Summary are the client's earlier result, as are
/// IncidentId (the client's own grouping), IncidentStatus and Address.</summary>
public sealed record HistoryCall(string? Id, string? Text, string? Timestamp = null, long? SourceId = null,
    string? SourceAlias = null, long? TalkgroupId = null, string? TalkgroupAlias = null, string? SpeakerChain = null,
    string? CallType = null, string? Summary = null, IReadOnlyList<Speaker>? Speakers = null,
    string? IncidentId = null, string? IncidentStatus = null, string? Address = null);
public sealed record TransmissionV2Request(TransmissionCall? Transmission, IReadOnlyList<HistoryCall>? History = null,
    string? Service = null, string? DefaultCity = null, string? DefaultState = null);
/// <summary>One transmission of an incident, with the per-call analysis the client already stored.</summary>
public sealed record IncidentCall(string? Id, string? Text, string? Timestamp = null, long? SourceId = null,
    string? SourceAlias = null, long? TalkgroupId = null, string? TalkgroupAlias = null, string? CallType = null,
    string? Summary = null, string? IncidentStatus = null, string? Address = null, string? MatchedAddress = null);
public sealed record IncidentSummaryRequest(IReadOnlyList<IncidentCall>? Calls, string? Service = null);
public sealed record IncidentTimelineEntry(string CallId, string? Time, string? Unit, string Event);
public sealed record IncidentSummaryResponse(string Headline, string Summary, string? CallType, string? Status,
    IReadOnlyList<string> Units, IReadOnlyList<IncidentTimelineEntry> Timeline, int Omitted);
/// <summary>
/// EarlierCallIds are history calls without a place or incident of their own that this call explains:
/// the client should put them in this call's incident. Absent when there are none.
/// </summary>
public sealed record TransmissionV2Response(string CallType, string? Service, string Summary,
    string? IncidentStatus, AddressResponse Location, string? RelatedCallId, string? LocationSource,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? EarlierCallIds = null);

public sealed record UnitStatusCall(string? Text, string? Speaker);
public sealed record UnitStatusRequest(IReadOnlyList<UnitStatusCall>? Calls,
    string? DefaultCity = null, string? DefaultState = null, IReadOnlyList<string>? Towns = null);
/// <summary>Statuses holds one list per call, in the order sent.</summary>
public sealed record UnitStatusResponse(IReadOnlyList<IReadOnlyList<UnitStatus>> Statuses);

public sealed class TransmissionOperationFilter : IOperationFilter
{
    internal static OpenApiSchema ResponseSchema(OperationFilterContext context, bool allowNull = false,
        Type? responseType = null)
    {
        var choices = new List<IOpenApiSchema>
        {
            context.SchemaGenerator.GenerateSchema(responseType ?? typeof(TransmissionResponse), context.SchemaRepository),
            new OpenApiSchema { Type = JsonSchemaType.Object, MaxProperties = 0, AdditionalPropertiesAllowed = false }
        };
        if (allowNull) choices.Add(new OpenApiSchema { Type = JsonSchemaType.Null });
        return new OpenApiSchema { OneOf = choices };
    }

    public void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        var type = context.ApiDescription.RelativePath switch
        {
            "transmission" => typeof(TransmissionResponse),
            "v2/transmission" => typeof(TransmissionV2Response),
            _ => null
        };
        if (type is null) return;
        operation.Responses!["200"].Content!["application/json"].Schema = ResponseSchema(context, responseType: type);
    }
}

// The transcription handler reads the multipart form manually, so ApiExplorer
// cannot infer its upload fields from the handler parameters.
public sealed class TranscriptionOperationFilter : IOperationFilter
{
    public void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        if (context.ApiDescription.RelativePath != "transcribe") return;
        operation.RequestBody = new OpenApiRequestBody
        {
            Required = true,
            Content = new Dictionary<string, OpenApiMediaType>
            {
                ["multipart/form-data"] = new()
                {
                    Schema = new OpenApiSchema
                    {
                        Type = JsonSchemaType.Object,
                        Required = new HashSet<string> { "file" },
                        Properties = new Dictionary<string, IOpenApiSchema>
                        {
                            ["file"] = new OpenApiSchema { Type = JsonSchemaType.String, Format = "binary", Description = "WAV audio (16 kHz mono recommended)." },
                            ["model"] = new OpenApiSchema { Type = JsonSchemaType.String, Description = "Optional model ID from /models; defaults to the configured model." },
                            ["prompt"] = new OpenApiSchema { Type = JsonSchemaType.String, Description = "Optional decoding context for Whisper models; defaults to the configured prompt. Parakeet models ignore it." },
                            ["includeMetadata"] = new OpenApiSchema { Type = JsonSchemaType.Boolean, Description = "Set true to extract incident metadata and location from the transcript; defaults to false." },
                            ["recordedAt"] = new OpenApiSchema { Type = JsonSchemaType.String, Format = "date-time", Description = "Optional ISO 8601 time the audio was recorded (UTC when no offset is given). Transcript correction writes a spoken clock time as H:MM only when it matches this time; defaults to now." },
                            ["service"] = new OpenApiSchema { Type = JsonSchemaType.String, Description = "Optional police or fire context for metadata extraction." },
                            ["defaultCity"] = new OpenApiSchema { Type = JsonSchemaType.String, MaxLength = 100, Description = "User's default city for metadata lookup; spoken city takes precedence. Falls back to server configuration." },
                            ["defaultState"] = new OpenApiSchema { Type = JsonSchemaType.String, MaxLength = 100, Description = "User's default state for metadata lookup; spoken state takes precedence. Falls back to server configuration." }
                        }
                    }
                }
            }
        };
        operation.Responses!["200"].Content!["application/json"].Schema = new OpenApiSchema
        {
            OneOf = [
                new OpenApiSchema
                {
                    Type = JsonSchemaType.Object, AdditionalPropertiesAllowed = false,
                    Required = new HashSet<string> { "text" },
                    Properties = new Dictionary<string, IOpenApiSchema>
                    {
                        ["text"] = new OpenApiSchema { Type = JsonSchemaType.String }
                    }
                },
                new OpenApiSchema
                {
                    Type = JsonSchemaType.Object, AdditionalPropertiesAllowed = false,
                    Required = new HashSet<string> { "text", "metadata", "metadataError" },
                    Properties = new Dictionary<string, IOpenApiSchema>
                    {
                        ["text"] = new OpenApiSchema { Type = JsonSchemaType.String },
                        ["metadata"] = TransmissionOperationFilter.ResponseSchema(context, true),
                        ["metadataError"] = new OpenApiSchema { Type = JsonSchemaType.String | JsonSchemaType.Null }
                    }
                }
            ]
        };
    }
}
