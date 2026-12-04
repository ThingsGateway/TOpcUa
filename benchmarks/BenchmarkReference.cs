using System;
using System.IO;
using System.Security.Cryptography;

namespace TGateway.OpcUa.Benchmarks;

/// <summary>
/// 在计量外验证实际加载的官方程序集与冻结源码构建产物相同，防止传递包悄悄替换基线。
/// </summary>
internal static class BenchmarkReference
{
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
    }
}
