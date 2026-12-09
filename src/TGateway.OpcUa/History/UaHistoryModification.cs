using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 一次提交中修改记录共用的不可变审计事实，随最后一个归档或读取快照释放。
/// </summary>
internal sealed record UaHistoryModification(UaHistoryUpdateContext Context, HistoryUpdateType UpdateType);
