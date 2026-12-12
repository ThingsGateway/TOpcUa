using Microsoft.Extensions.Logging;

namespace TOpcUa.TransportBenchmarks;

/// <summary>官方独立进程将警告和错误写入独立诊断流，保留传输断链的原始原因。</summary>
internal sealed class ReferenceTelemetry : Opc.Ua.TelemetryContextBase
{
    /// <summary>共享工厂只启用警告以上级别，正常请求不进行正文格式化。</summary>
    private static readonly ILoggerFactory Logs = Microsoft.Extensions.Logging.LoggerFactory.Create(static builder =>
        builder.SetMinimumLevel(LogLevel.Warning).AddProvider(new ReferenceLogProvider()));

    /// <summary>诊断只写标准错误，不能污染标准输出上的测量控制协议。</summary>
    internal ReferenceTelemetry() : base(Logs)
    {
    }
}
