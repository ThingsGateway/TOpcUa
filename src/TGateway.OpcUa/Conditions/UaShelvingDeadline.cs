namespace TGateway.OpcUa;

/// <summary>搁置变更时原子发布的不可变单调期限，采样借用快照而不取得条件目录锁，也不为每次读取分配对象。</summary>
internal sealed record UaShelvingDeadline(long Started, double Milliseconds);
