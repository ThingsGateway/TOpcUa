namespace TGateway.OpcUa.PerformanceLauncher;

/// <summary>保留原数值数组规模和确定性分布。</summary>
internal sealed partial class NumericArrayBenchmarks
{
    /// <summary>每个元素使用原整型边界分布，解码复用准备好的独立正文。</summary>
    internal void Prepare()
    {
        _values = new int[ElementCount];
        for (var index = 0; index < _values.Length; index++) _values[index] = unchecked(index * 7919 + int.MinValue);
        _encoded = FoundationEncode().ToArray();
    }
}
