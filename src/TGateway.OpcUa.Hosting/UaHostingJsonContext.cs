using System.Text.Json.Serialization;

namespace TGateway.OpcUa.Hosting;

/// <summary>全部配置类型由系统源生成器在编译期闭包，显式禁止未知字段及不可空成员的null值。</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, RespectNullableAnnotations = true, AllowDuplicateProperties = false)]
[JsonSerializable(typeof(UaHostingConfiguration))]
public partial class UaHostingJsonContext : JsonSerializerContext;
