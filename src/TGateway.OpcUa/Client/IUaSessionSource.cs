using System;

namespace TGateway.OpcUa;

/// <summary>内建传输共同提供的逻辑会话来源，消费者无需依赖TCP或HTTPS的具体实现。</summary>
internal interface IUaSessionSource
{
    /// <summary>当前已激活的逻辑认证标识，关闭或失效后为空。</summary>
    UaNodeId AuthenticationToken { get; }

    /// <summary>固定一次多步骤操作的原会话，不能在切换后借用新身份。</summary>
    IUaServiceTransport CaptureSession();

    /// <summary>真实会话替换或退休时同步失效消费者缓存，HTTP物理连接重建不触发。</summary>
    event Action? SessionContextChanged;
}
