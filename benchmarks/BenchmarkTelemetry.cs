using Microsoft.Extensions.Logging.Abstractions;

namespace TGateway.OpcUa.Benchmarks;

/// <summary>
/// 官方对照编码器的无输出诊断上下文，不在测量中创建日志设施。
/// </summary>
internal sealed class BenchmarkTelemetry : Opc.Ua.TelemetryContextBase
{
    /// <summary>
    /// 使用固定空日志工厂，避免业务负载中混入控制台 I/O。
    /// </summary>
    internal BenchmarkTelemetry() : base(NullLoggerFactory.Instance)
    {
    }
}
