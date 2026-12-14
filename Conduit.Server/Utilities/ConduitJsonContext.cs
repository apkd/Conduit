using System.Text.Json.Serialization;

namespace Conduit;

// fast-path generation treats the shared DTO fields and wrapper properties as conflicting
// JSON names, even though fields are excluded. Metadata mode correctly filters them first.
[JsonSourceGenerationOptions(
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
