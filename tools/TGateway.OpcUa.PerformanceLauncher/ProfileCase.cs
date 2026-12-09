using System;

namespace TGateway.OpcUa.PerformanceLauncher;

/// <summary>菜单只保存轻量身份和惰性工厂，选中场景后才构造输入与协议资源。</summary>
internal sealed record ProfileCase(string Group, string Operation, string Parameters, bool IsTransport,
    Func<int, string, ProfileWorkload> Create)
{
    /// <summary>完整身份用于菜单、搜索和结果文件，避免不同参数的记录混淆。</summary>
    public override string ToString() => $"{Group} | {Operation} | {Parameters}";
}
