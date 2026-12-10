namespace TGateway.OpcUa.PerformanceLauncher;

/// <summary>交互采样按同一读写服务场景准备请求与独占线缓冲。</summary>
internal sealed partial class ServiceMessageBenchmarks
{
    /// <summary>准备阶段固定输入，计量阶段只执行所选的编码或解码。</summary>
    internal void Prepare()
    {
        _request = CreateRequest();
        _wire = FoundationEncode();
    }
}
