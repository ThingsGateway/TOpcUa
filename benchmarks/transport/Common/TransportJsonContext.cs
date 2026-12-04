using System.Text.Json.Serialization;

namespace TGateway.OpcUa.TransportBenchmarks;

/// <summary>
/// 控制消息及全部嵌套计量类型使用静态JSON元数据，使JIT与NativeAOT采用相同输出路径。
/// </summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(TransportMessage))]
internal partial class TransportJsonContext : JsonSerializerContext;
