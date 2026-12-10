namespace TOpcUa.PerformanceLauncher;

/// <summary>在当前进程中准备一份标准通道消息，供独立的编码或解码采样使用。</summary>
internal sealed partial class ChannelMessageBenchmarks
{
    /// <summary>模型与输入字节在启动测量前就绪，循环内只执行所选操作。</summary>
    internal void Prepare()
    {
        _message = CreateMessage();
        _wire = FoundationEncode();
    }
}
