using System.Text.Json.Serialization;

namespace TOpcUa;

/// <summary>证书文件的静态JSON元数据，不依赖反射序列化或运行时类型发现。</summary>
[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(UaStoredApplicationCertificate))]
internal sealed partial class UaServerConfigurationJsonContext : JsonSerializerContext;
