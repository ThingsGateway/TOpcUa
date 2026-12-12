using Microsoft.Extensions.Logging;

namespace TOpcUa.TransportBenchmarks;

/// <summary>为官方传输与服务组件创建只记录异常级别的独立诊断器。</summary>
internal sealed class ReferenceLogProvider : ILoggerProvider
{
    /// <summary>类别保留真实组件身份，便于关联客户端与服务器的同次断链。</summary>
    public ILogger CreateLogger(string categoryName) => new ReferenceLogger(categoryName);

    /// <summary>日志直接使用进程错误流，提供器不拥有额外流或后台任务。</summary>
    public void Dispose() { }
}
