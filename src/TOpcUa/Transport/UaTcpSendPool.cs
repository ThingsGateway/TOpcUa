using TUtility.Collections;

namespace TOpcUa;

/// <summary>有界复用发送载体，归还时立即解除对外部帧缓冲的引用。</summary>
internal sealed class UaTcpSendPool() : Pool<UaTcpSendMessage>(256, true)
{
    /// <summary>仅在并发峰值耗尽空闲载体时创建实例。</summary>
    protected override UaTcpSendMessage OnCreate() => new();

    /// <summary>发送已经等待结束，清除负载后才向其他连接发布空闲载体。</summary>
    public override bool Return(UaTcpSendMessage value)
    {
        value.Reset();
        return base.Return(value);
    }
}
