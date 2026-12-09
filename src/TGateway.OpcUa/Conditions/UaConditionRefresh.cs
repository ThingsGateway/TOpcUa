namespace TGateway.OpcUa;

/// <summary>一个事件项的有界刷新序列；撤权槽位清空正文但保留容量，全部消费后统一归还刷新预算。</summary>
internal sealed record UaConditionRefresh(UaEvent?[] Events, System.Collections.Generic.HashSet<UaConditionScopeKey>? Scopes = null);
