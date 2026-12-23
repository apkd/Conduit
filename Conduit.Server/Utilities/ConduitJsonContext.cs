using System.Text.Json;
using System.Text.Json.Serialization;

namespace Conduit;

// fast-path generation treats the shared DTO fields and wrapper properties as conflicting
// JSON names, even though fields are excluded. Metadata mode correctly filters them first.
[JsonSourceGenerationOptions(
    Converters = [typeof(UnityTimeConverter)],
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower
)]
[JsonSerializable(typeof(BridgeMessage))]
[JsonSerializable(typeof(BridgeProjectHandshake))]
[JsonSerializable(typeof(BridgeCommand))]
[JsonSerializable(typeof(BridgeCommandResult))]
[JsonSerializable(typeof(BridgeExceptionInfo))]
[JsonSerializable(typeof(BridgeArtifact))]
[JsonSerializable(typeof(BridgeEndpointDescriptor))]
[JsonSerializable(typeof(BridgeAssemblyReferenceManifest))]
[JsonSerializable(typeof(BridgeAssemblyReference))]
[JsonSerializable(typeof(UnityPingSnapshot))]
[JsonSerializable(typeof(OpenSceneRecord))]
[JsonSerializable(typeof(RecentProjectDocument))]
[JsonSerializable(typeof(RecentProjectRecord))]
[JsonSerializable(typeof(ToolExecutionResult))]
[JsonSerializable(typeof(ModelContextProtocol.Protocol.CallToolResult))]
[JsonSerializable(typeof(ToolExceptionInfo))]
[JsonSerializable(typeof(ProjectListItem))]
[JsonSerializable(typeof(ProfilerRecordAction))]
[JsonSerializable(typeof(RecordAction))]
[JsonSerializable(typeof(RecordingPoll))]
[JsonSerializable(typeof(ProfilerOverviewMode))]
[JsonSerializable(typeof(ProfilerBrowseSort))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(double?))]
[JsonSerializable(typeof(float))]
[JsonSerializable(typeof(int?))]
partial class ConduitJsonContext : JsonSerializerContext { }

/// <summary>Unity's serializer cannot leave out a field, so a missing time is an empty string.</summary>
sealed class UnityTimeConverter : JsonConverter<DateTimeOffset>
{
    public override DateTimeOffset Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        => reader.ValueTextEquals("") ? default : reader.GetDateTimeOffset();

    public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options)
        => writer.WriteStringValue(value);
}
