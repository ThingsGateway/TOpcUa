using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;

namespace TGateway.OpcUa.Benchmarks;

/// <summary>
/// 在计量外验证实际加载的官方程序集与冻结源码构建产物相同，防止传递包悄悄替换基线。
/// </summary>
internal static class BenchmarkReference
{
    /// <summary>同一固定宿主只核对一次完整依赖闭包；外层运行器仍在结束时重新核对所有冻结文件。</summary>
    private static bool _verified;

    /// <summary>为对照编码器设置与候选实现一致的数组、消息、字符串、字节串和嵌套深度上限。</summary>
    internal static Opc.Ua.ServiceMessageContext CreateContext(UaEncodingLimits limits)
    {
        var context = Opc.Ua.ServiceMessageContext.CreateEmpty(new BenchmarkTelemetry());
        context.MaxArrayLength = limits.MaxArrayLength;
        context.MaxMessageSize = limits.MaxMessageLength;
        context.MaxStringLength = limits.MaxByteStringLength;
        context.MaxByteStringLength = limits.MaxByteStringLength;
        context.MaxEncodingNestingLevels = limits.MaxDepth;
        return context;
    }

    /// <summary>
    /// 用户令牌和证书包装必须分别来自冻结的两个程序集，不能只验证 Core 而遗漏历史传递类型。
    /// </summary>
    internal static void VerifyIdentityComponents()
    {
        var artifacts = Environment.GetEnvironmentVariable("OPCUA_ARTIFACTS")
            ?? throw new InvalidOperationException("Benchmark task paths are not configured.");
        foreach (var loaded in new[] { typeof(Opc.Ua.UserNameIdentityToken).Assembly, typeof(Opc.Ua.Security.Certificates.Certificate).Assembly })
        {
            var name = loaded.GetName();
            var expected = Path.GetFullPath(Path.Combine(artifacts, "..", "reference", "bin", name.Name!, "Release", "net10.0", name.Name + ".dll"));
            using var original = File.OpenRead(expected);
            using var actual = File.OpenRead(loaded.Location);
            var expectedHash = SHA256.HashData(original);
            var actualHash = SHA256.HashData(actual);
            if (name.Version != new Version(2, 0, 3, 0) || !expectedHash.AsSpan().SequenceEqual(actualHash))
                throw new InvalidOperationException("An identity benchmark component does not match its frozen source build.");
            Console.WriteLine($"ReferenceIdentityComponent: {loaded.FullName}; SHA256={Convert.ToHexString(actualHash)}");
        }
    }

    /// <summary>
    /// 安全负载另外固定实际包含 P_SHA256 的 Core 程序集，避免只核对 Types 却载入历史 Core 包。
    /// </summary>
    internal static void VerifyCore()
    {
        var artifacts = Environment.GetEnvironmentVariable("OPCUA_ARTIFACTS")
            ?? throw new InvalidOperationException("Benchmark task paths are not configured.");
        var expected = Path.GetFullPath(Path.Combine(artifacts, "..", "reference", "bin", "Opc.Ua.Core", "Release", "net10.0", "Opc.Ua.Core.dll"));
        var loaded = typeof(Opc.Ua.Utils).Assembly;
        using var original = File.OpenRead(expected);
        using var actual = File.OpenRead(loaded.Location);
        var expectedHash = SHA256.HashData(original);
        var actualHash = SHA256.HashData(actual);
        if (loaded.GetName().Version != new Version(2, 0, 3, 0) || !expectedHash.AsSpan().SequenceEqual(actualHash))
            throw new InvalidOperationException("The loaded OPC UA Core does not match the frozen source build.");
        Console.WriteLine($"ReferenceCore: {loaded.FullName}; SHA256={Convert.ToHexString(actualHash)}");
    }

    /// <summary>
    /// 同时比较版本和完整文件摘要，任一身份不符都中止基准而不输出可用性能结论。
    /// </summary>
    internal static void Verify()
    {
        if (_verified) return;
        var artifacts = Environment.GetEnvironmentVariable("OPCUA_ARTIFACTS")
            ?? throw new InvalidOperationException("Benchmark task paths are not configured.");
        var expected = Path.GetFullPath(Path.Combine(artifacts, "..", "reference", "bin", "Opc.Ua.Types", "Release", "net10.0", "Opc.Ua.Types.dll"));
        var loaded = typeof(Opc.Ua.BinaryEncoder).Assembly;
        using var original = File.OpenRead(expected);
        using var actual = File.OpenRead(loaded.Location);
        var expectedHash = SHA256.HashData(original);
        var actualHash = SHA256.HashData(actual);
        if (loaded.GetName().Version != new Version(2, 0, 3, 0) || !expectedHash.AsSpan().SequenceEqual(actualHash))
        {
            throw new InvalidOperationException("The loaded OPC UA benchmark reference does not match the frozen source build.");
        }

        Console.WriteLine($"Reference: {loaded.FullName}; SHA256={Convert.ToHexString(actualHash)}");
        var candidateHash = Environment.GetEnvironmentVariable("OPCUA_CANDIDATE_SHA256")
            ?? throw new InvalidOperationException("The candidate runtime identity is not configured.");
        using var candidate = File.OpenRead(typeof(UaBinaryWriter).Assembly.Location);
        var loadedCandidateHash = Convert.ToHexString(SHA256.HashData(candidate));
        if (!string.Equals(candidateHash, loadedCandidateHash, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"The loaded candidate runtime changed after the benchmark snapshot. Expected {candidateHash}; actual {loadedCandidateHash}; path {typeof(UaBinaryWriter).Assembly.Location}.");
        }

        Console.WriteLine($"Candidate: {typeof(UaBinaryWriter).Assembly.FullName}; SHA256={loadedCandidateHash}");
        VerifyCandidateDependencies();
        _verified = true;
    }

    /// <summary>
    /// 按宿主实际选择的相对运行时路径核对完整依赖快照，包含平台专用实现而非同名占位程序集。
    /// </summary>
    private static void VerifyCandidateDependencies()
    {
        var candidate = Environment.GetEnvironmentVariable("OPCUA_CANDIDATE_ASSEMBLY")
            ?? throw new InvalidOperationException("The frozen candidate runtime is not configured.");
        var directory = Path.GetDirectoryName(Path.GetFullPath(candidate))!;
        var pending = new Stack<Assembly>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        pending.Push(typeof(UaBinaryWriter).Assembly);
        pending.Push(typeof(TouchSocket.Core.ByteBlock).Assembly);
        pending.Push(typeof(TouchSocket.Sockets.TcpClient).Assembly);
        pending.Push(Assembly.Load("TGateway.Foundation"));

        while (pending.TryPop(out var loaded))
        {
            var name = loaded.GetName().Name!;
            if (!visited.Add(name))
                continue;

            var relative = Path.GetRelativePath(AppContext.BaseDirectory, loaded.Location);
            var path = Path.Combine(directory, relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                ? name + ".dll" : relative);
            using var expected = File.OpenRead(path);
            using var actual = File.OpenRead(loaded.Location);
            var actualHash = SHA256.HashData(actual);
            if (!SHA256.HashData(expected).AsSpan().SequenceEqual(actualHash))
                throw new InvalidOperationException($"A candidate dependency differs from the frozen runtime: {loaded.FullName}; path {loaded.Location}.");

            Console.WriteLine($"CandidateDependency: {loaded.FullName}; SHA256={Convert.ToHexString(actualHash)}");
            foreach (var reference in loaded.GetReferencedAssemblies())
            {
                if (File.Exists(Path.Combine(directory, reference.Name + ".dll")))
                    pending.Push(Assembly.Load(reference));
            }
        }
    }
}
