using Microsoft.Extensions.Logging.Abstractions;

namespace TGateway.OpcUa.TransportBenchmarks;

/// <summary>官方独立进程使用无输出日志上下文，保留其内部计量和真实后台生命周期。</summary>
internal sealed class ReferenceTelemetry : Opc.Ua.TelemetryContextBase
{
    /// <summary>日志不写控制协议通道，操作失败由进程入口完整报告。</summary>
    internal ReferenceTelemetry() : base(NullLoggerFactory.Instance)
    {
    }
}
