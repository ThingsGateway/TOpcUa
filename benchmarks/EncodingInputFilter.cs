using System;
using System.Collections.Generic;

using BenchmarkDotNet.Filters;
using BenchmarkDotNet.Running;

namespace TGateway.OpcUa.Benchmarks;

/// <summary>按完整输入身份选择编码负载，并排除缺少外部元数据的 RawData 解码。</summary>
internal sealed class EncodingInputFilter : IFilter
{
    /// <summary>空集合表示运行整个套件；精确匹配避免 Array 同时选中 Array1 和 Array16384。</summary>
    private readonly HashSet<string> _selectedInputs = new(
        (Environment.GetEnvironmentVariable("OPCUA_BENCHMARK_INPUTS") ?? string.Empty)
            .Split(';', StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);

    /// <summary>共同入口排除必须借助外部模型才能解码的正文，交互菜单与自动作业保持相同边界。</summary>
    internal static bool IsSupported(object? input, string methodName)
        => input is not TextEncodingInput { RequiresMetadata: true }
            || !methodName.EndsWith("Decode", StringComparison.Ordinal);

    /// <summary>基准参数携带准确的元数据要求，过滤结果同时由运行器的操作身份合同核对。</summary>
    public bool Predicate(BenchmarkCase benchmarkCase)
    {
        foreach (var parameter in benchmarkCase.Parameters.Items)
        {
            if (parameter.Name == "Input" && _selectedInputs.Count != 0
                && !_selectedInputs.Contains(parameter.Value.ToString()!)) return false;
            if (!IsSupported(parameter.Value, benchmarkCase.Descriptor.WorkloadMethod.Name)) return false;
        }
        return true;
    }
}
