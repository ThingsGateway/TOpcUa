using System;

using BenchmarkDotNet.Attributes;

namespace TGateway.OpcUa.Benchmarks;

/// <summary>
/// 比较通道初建或续期时双方向完整派生，双方均包含所选策略的两份最终独占数组。
/// </summary>
[MemoryDiagnoser]
public class SecurityKeyDerivationBenchmarks
{
    /// <summary>
    /// 两种实际材料长度覆盖 AES128 与 AES256，PSS 与 Basic 的派生算法及长度相同。
    /// </summary>
    [Params(UaSecurityPolicies.Basic256Sha256, UaSecurityPolicies.Aes128_Sha256_RsaOaep)]
    public string PolicyUri { get; set; } = UaSecurityPolicies.Basic256Sha256;

    /// <summary>
    /// 计量前解析一次的静态生成计划，热点不解析字符串或重新建立元数据。
    /// </summary>
    private UaRsaSecurityPolicy _policy = null!;

    /// <summary>
    /// 测量前建立的客户端固定 nonce，避免把随机数或初始化计入派生。
    /// </summary>
    private byte[] _clientNonce = null!;

    /// <summary>
    /// 服务端使用不同 nonce，能够检出方向颠倒。
    /// </summary>
    private byte[] _serverNonce = null!;

    /// <summary>
    /// 固定加载程序集并检查两个完整方向及输出所有权，原语基准不表示线上消息已经实现。
    /// </summary>
    [GlobalSetup]
    public void Setup()
    {
        BenchmarkReference.Verify();
        BenchmarkReference.VerifyCore();
        _policy = UaRsaSecurityPolicy.Resolve(PolicyUri);
        _clientNonce = new byte[32];
        _serverNonce = new byte[32];
        for (var index = 0; index < _clientNonce.Length; index++)
        {
            _clientNonce[index] = (byte)index;
            _serverNonce[index] = (byte)(byte.MaxValue - index);
        }
        var official = OfficialDerive();
        var generated = FoundationDerive();
        if (!official.Client.AsSpan().SequenceEqual(generated.Client) || !official.Server.AsSpan().SequenceEqual(generated.Server)
            || official.Client.Length != _policy.KeyMaterialLength || official.Server.Length != _policy.KeyMaterialLength)
            throw new InvalidOperationException("Key derivation benchmark output differs.");
        var later = FoundationDerive();
        if (ReferenceEquals(generated.Client, later.Client) || ReferenceEquals(generated.Server, later.Server)
            || ReferenceEquals(generated.Client, generated.Server))
            throw new InvalidOperationException("Key derivation benchmark output ownership differs.");
    }

    /// <summary>
    /// 使用冻结上游通道的直接 P_SHA256 入口，不额外经过可替换 provider 或增加输出复制。
    /// </summary>
    [Benchmark(Baseline = true)]
    public (byte[] Client, byte[] Server) OfficialDerive()
    {
        return (Opc.Ua.Utils.PSHA256(_serverNonce, null, _clientNonce, 0, _policy.KeyMaterialLength),
            Opc.Ua.Utils.PSHA256(_clientNonce, null, _serverNonce, 0, _policy.KeyMaterialLength));
    }

    /// <summary>
    /// 最终输出数组的成本仍在计量内，内部使用生产增量生成参数和真实密码原语。
    /// </summary>
    [Benchmark]
    public (byte[] Client, byte[] Server) FoundationDerive()
    {
        var client = new byte[_policy.KeyMaterialLength];
        var server = new byte[_policy.KeyMaterialLength];
        UaRsaSha256.DeriveKeys(_clientNonce, _serverNonce, client, server, _policy);
        return (client, server);
    }
}
