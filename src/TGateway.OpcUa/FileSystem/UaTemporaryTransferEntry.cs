namespace TGateway.OpcUa;

/// <summary>
/// 同一个临时句柄的生成选项与空闲计时；状态只在传输目录锁内改变，真实I/O由UaOpenFile拥有。
/// </summary>
internal sealed class UaTemporaryTransferEntry
{
    /// <summary>会话与文件三重绑定的实际流资源。</summary>
    internal required UaOpenFile File { get; init; }

    /// <summary>保留原始生成选项供Commit使用，不通过后继请求替换。</summary>
    internal required UaVariant Options { get; init; }

    /// <summary>完整模型发布后才允许文件方法或Commit取得此条目。</summary>
    internal bool Published { get; set; }

    /// <summary>非零表示服务器正在生成或执行已接纳的方法，不能误判成客户端空闲。</summary>
    internal int ActiveOperations { get; set; } = 1;

    /// <summary>最近一次方法完成的单调时间戳，UTC调整不延长资源租期。</summary>
    internal long LastActivity { get; set; }
}
