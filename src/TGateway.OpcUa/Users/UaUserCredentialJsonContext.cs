using System.Text.Json.Serialization;

namespace TGateway.OpcUa;

/// <summary>凭据文件只使用编译期JSON元数据，NativeAOT不需要反射回退。</summary>
[JsonSourceGenerationOptions(UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(UaUserCredentialDocument))]
internal sealed partial class UaUserCredentialJsonContext : JsonSerializerContext;
