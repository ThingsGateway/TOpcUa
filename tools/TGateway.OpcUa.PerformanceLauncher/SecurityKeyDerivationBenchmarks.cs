namespace TGateway.OpcUa.PerformanceLauncher;

/// <summary>准备双方向密钥派生的固定挑战和策略。</summary>
internal sealed partial class SecurityKeyDerivationBenchmarks
{
    /// <summary>客户端和服务端挑战不同，正式负载仍产生两份独占密钥数组。</summary>
    internal void Prepare()
    {
        _policy = UaRsaSecurityPolicy.Resolve(PolicyUri);
        _clientNonce = new byte[_policy.NonceLength];
        _serverNonce = new byte[_policy.NonceLength];
        for (var index = 0; index < _clientNonce.Length; index++)
        {
            _clientNonce[index] = (byte)index;
            _serverNonce[index] = (byte)(byte.MaxValue - index);
        }
    }
}
