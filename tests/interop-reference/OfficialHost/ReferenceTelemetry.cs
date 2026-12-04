using Microsoft.Extensions.Logging.Abstractions;

namespace TGateway.OpcUa.InteropReference;

/// <summary>
/// 官方互操作进程独占无输出日志上下文，协议失败由宿主入口完整报告。
/// </summary>
internal sealed class ReferenceTelemetry : Opc.Ua.TelemetryContextBase
{
    /// <summary>
    /// 固定空日志工厂，避免依赖网关或全局诊断注册。
    /// </summary>
    internal ReferenceTelemetry() : base(NullLoggerFactory.Instance)
    {
    }
}
