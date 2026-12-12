namespace TOpcUa.TransportBenchmarks;

/// <summary>权限变更和未知应用证书均通过真实受保护服务验证拒绝及后续可用性。</summary>
internal static class SecurityContract
{
    /// <summary>安全负载保留独立入口，不能降级成普通读取。</summary>
    internal static bool IsWorkload(string workload) => workload is "SecurityPermissions" or "SecurityTrustReject";
}
