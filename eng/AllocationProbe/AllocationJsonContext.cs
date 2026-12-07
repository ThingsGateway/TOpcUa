using System.Text.Json.Serialization;

namespace TGateway.OpcUa.AllocationProbe;

/// <summary>诊断结果使用编译期生成的序列化入口，关闭反射仍可输出完整报告。</summary>
[JsonSerializable(typeof(AllocationTraceReport))]
[JsonSourceGenerationOptions(WriteIndented = true)]
internal partial class AllocationJsonContext : JsonSerializerContext
{
}
