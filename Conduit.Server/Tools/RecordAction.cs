using System.Text.Json.Serialization;

namespace Conduit;

/// <summary>Controls the Editor's active video recording.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RecordAction>))]
public enum RecordAction
{
    [JsonStringEnumMemberName("start")]
    Start,

    [JsonStringEnumMemberName("status")]
    Status,

    [JsonStringEnumMemberName("stop")]
    Stop,

    [JsonStringEnumMemberName("wait")]
    Wait,
}
