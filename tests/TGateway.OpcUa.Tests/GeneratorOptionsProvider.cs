using System.Collections.Generic;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 通过真实 Roslyn 配置入口提供 AdditionalFile 元数据，不修改生成器内部状态。
/// </summary>
internal sealed class GeneratorOptionsProvider : AnalyzerConfigOptionsProvider
{
    /// <summary>
    /// 本次编译显式指定的模型命名空间与类型名。
    /// </summary>
    private readonly AnalyzerConfigOptions _options;

    /// <summary>
    /// 只读配置快照在同一次增量运行中保持稳定。
    /// </summary>
    internal GeneratorOptionsProvider(string modelNamespace, string modelName)
    {
        _options = new GeneratorOptions(new Dictionary<string, string>
        {
            ["build_metadata.AdditionalFiles.UaModelNamespace"] = modelNamespace,
            ["build_metadata.AdditionalFiles.UaModelName"] = modelName
        });
    }

    /// <summary>
    /// 本夹具的元数据只属于 AdditionalFile，全局选项保持为空。
    /// </summary>
    public override AnalyzerConfigOptions GlobalOptions { get; } = new GeneratorOptions(new Dictionary<string, string>());

    /// <summary>
    /// 普通源码树不会继承业务模型元数据。
    /// </summary>
    public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => GlobalOptions;

    /// <summary>
    /// 当前输入文件使用调用方配置的稳定命名选项。
    /// </summary>
    public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => _options;
}

/// <summary>
/// 配置接口所需的只读键值适配，不包含编译或模型处理逻辑。
/// </summary>
internal sealed class GeneratorOptions(IReadOnlyDictionary<string, string> values) : AnalyzerConfigOptions
{
    /// <summary>
    /// 完全保留 Roslyn 键名，不把未声明的选项当作已有配置。
    /// </summary>
    public override bool TryGetValue(string key, out string value) => values.TryGetValue(key, out value!);
}
