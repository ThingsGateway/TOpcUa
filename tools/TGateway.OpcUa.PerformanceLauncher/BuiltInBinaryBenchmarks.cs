namespace TGateway.OpcUa.PerformanceLauncher;

/// <summary>为原内置值操作准备本库 Binary 正文。</summary>
internal sealed partial class BuiltInBinaryBenchmarks
{
    /// <summary>解码输入在运行前编码一次，正式操作仍创建自己的读取器和返回值。</summary>
    internal void Prepare() => _encoded = FoundationEncode().ToArray();
}
