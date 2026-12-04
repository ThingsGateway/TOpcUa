namespace TGateway.OpcUa;

/// <summary>同一次目录临界区捕获的保留事件与版本，只有版本仍一致时才允许提交刷新序列。</summary>
internal readonly record struct UaConditionCapture(UaEvent[] Events, long Revision);
