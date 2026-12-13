using System;

namespace TOpcUa.TransportBenchmarks;

/// <summary>官方独立进程将警告和错误写入独立诊断流，保留传输断链的原始原因。</summary>
internal sealed class ReferenceTelemetry : Opc.Ua.TelemetryContextBase
{
    /// <summary>共享工厂只启用警告以上级别，正常请求不进行正文格式化。</summary>
    private static readonly ILoggerFactory Logs = Microsoft.Extensions.Logging.LoggerFactory.Create(static builder =>
    {
        builder.SetMinimumLevel(LogLevel.Warning).AddProvider(new ReferenceLogProvider());
        // 单次故障诊断只展开监听接纳原因，普通测量仍维持原有日志级别。
        if (Environment.GetEnvironmentVariable("OPCUA_TRANSPORT_DIAGNOSTIC") == "1")
            builder.AddFilter("Opc.Ua.Bindings.TcpTransportListener", LogLevel.Debug)
                .AddFilter("Opc.Ua.Bindings.UaScConnectionAdmission", LogLevel.Debug);
    });

    /// <summary>诊断只写标准错误，不能污染标准输出上的测量控制协议。</summary>
    internal ReferenceTelemetry() : base(Logs)
    {
    }
}
