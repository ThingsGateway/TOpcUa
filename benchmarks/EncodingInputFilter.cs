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

    /// <summary>基准参数携带准确的元数据要求，过滤结果同时由运行器的操作身份合同核对。</summary>
    public bool Predicate(BenchmarkCase benchmarkCase)
    {
        foreach (var parameter in benchmarkCase.Parameters.Items)
        {
            if (parameter.Name == "Input" && _selectedInputs.Count != 0
                && !_selectedInputs.Contains(parameter.Value.ToString()!)) return false;
            if (parameter.Value is TextEncodingInput { RequiresMetadata: true }
                && benchmarkCase.Descriptor.WorkloadMethod.Name.EndsWith("Decode", StringComparison.Ordinal)) return false;
        }
        return true;
    }
}
