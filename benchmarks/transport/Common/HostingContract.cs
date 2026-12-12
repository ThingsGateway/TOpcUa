using System;
using System.IO;
using System.Security.Cryptography.X509Certificates;

namespace TOpcUa.TransportBenchmarks;

/// <summary>固定真实载体和证书来源，两个宿主不能把 HTTPS 或 WSS 回退为 TCP。</summary>
internal static class HostingContract
{
    /// <summary>载体是结果身份的一部分，由运行器显式传入。</summary>
    internal static string Scheme { get; } = ReadScheme();

    /// <summary>只有 TLS 载体需要在 None 策略下加载应用证书。</summary>
    internal static bool UsesTls => Scheme is "https" or "wss";

    /// <summary>HTTPS 使用完整混合服务、会话生命周期及实际取消恢复的独立入口。</summary>
    internal static bool IsWorkload(string workload) => workload is "HostingMixed" or "HostingLifecycle" or "HostingRecovery";

    /// <summary>私钥句柄属于本次宿主，监听器退出后才可释放。</summary>
    internal static X509Certificate2 LoadCertificate(bool server, bool privateKey)
    {
        var root = Environment.GetEnvironmentVariable("OPCUA_BENCHMARK_PKI")
            ?? throw new InvalidOperationException("TLS hosting requires the benchmark PKI directory.");
        var role = server ? "server" : "client";
        return privateKey ? X509CertificateLoader.LoadPkcs12FromFile(Path.Combine(root, role + ".pfx"), null,
            X509KeyStorageFlags.DefaultKeySet | X509KeyStorageFlags.Exportable)
            : X509CertificateLoader.LoadCertificateFromFile(Path.Combine(root, role + ".der"));
    }

    /// <summary>仅允许已经实现的载体，拼写错误直接拒绝。</summary>
    private static string ReadScheme()
    {
        var value = Environment.GetEnvironmentVariable("OPCUA_TRANSPORT_SCHEME") ?? "opc.tcp";
        return value is "opc.tcp" or "https" or "wss" ? value
            : throw new ArgumentException("The transport scheme is not supported.");
    }
}
