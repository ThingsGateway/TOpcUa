namespace TGateway.OpcUa;

/// <summary>一个事件项的有界刷新序列，首尾标记不受普通where过滤且不占用普通事件环容量。</summary>
internal sealed record UaConditionRefresh(UaEvent[] Events, System.Collections.Generic.HashSet<UaConditionScopeKey>? Scopes = null);
