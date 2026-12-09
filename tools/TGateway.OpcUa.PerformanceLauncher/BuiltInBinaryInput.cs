namespace TGateway.OpcUa.PerformanceLauncher;

/// <summary>一个具名输入只携带本库原生值，名称保持原始目录的类型和形状身份。</summary>
internal sealed record BuiltInBinaryInput(string Name, UaVariant Candidate)
{
    /// <summary>参数显示使用稳定名称，避免展开整个数组。</summary>
    public override string ToString() => Name;
}
