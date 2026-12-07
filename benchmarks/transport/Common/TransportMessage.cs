namespace TGateway.OpcUa.TransportBenchmarks;

/// <summary>
/// 标准输入输出只传递计量阶段和结果，不通过控制通道伪造业务响应。
/// </summary>
internal sealed record TransportMessage(string Kind, TransportSnapshot? Snapshot = null,
    TransportSnapshot? AfterCollection = null, TransportRunResult? Result = null, TransportSecurity? Security = null);
