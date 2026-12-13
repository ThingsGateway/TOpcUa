using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

using TUtility;

namespace TOpcUa;

/// <summary>为结构字典和装箱数组提供同一份静态元数据，其余基础值复用工具库的 AOT 合同。</summary>
[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(Dictionary<string, object>))]
[JsonSerializable(typeof(object[]))]
internal partial class UaValueJsonContext : JsonSerializerContext
{
    /// <summary>结构字典、基础值和嵌套数组共用显式生成目录，不在运行时反射创建类型。</summary>
    internal static JsonSerializerOptions ValueOptions { get; }

    /// <summary>等待生成部分的 Default 初始化完成后组合目录，避免静态字段顺序丢失本地类型。</summary>
    static UaValueJsonContext()
    {
        ValueOptions = new(FoundationJsonSerializerContext.Default.Options)
        {
            TypeInfoResolver = JsonTypeInfoResolver.Combine(Default, FoundationJsonSerializerContext.Default)
        };
    }
}
