using System.Text.Json.Serialization;

namespace ManagedCode.FreeHand;

/// <summary>Session state values stored by FreeHand in the Agent Framework state bag, serialized without reflection.</summary>
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(string))]
internal sealed partial class FreeHandJsonContext : JsonSerializerContext;
