using System;
using System.Security.Cryptography;

namespace TOpcUa;

/// <summary>
/// 单次OPN或用户封装拥有的临时ECDH身份，公开定宽X和Y，原生私钥由交换独占。
/// </summary>
internal sealed class UaEccKeyExchange : UaEphemeralKeyExchange
{
    /// <summary>
    /// 当前交换的私钥句柄不与证书签名私钥或下一代Token复用。
    /// </summary>
    private readonly ECDiffieHellman _key;

    /// <summary>
    /// 本地临时公钥在交换生命周期中保持不变，发送者需要独占副本时自行复制。
    /// </summary>
    private readonly byte[] _publicKey;

    /// <summary>
    /// 对端点必须使用固定生成曲线验证，不接受从网络公钥推测曲线。
    /// </summary>
    private readonly UaEccSecurityPolicy _policy;

    /// <summary>
    /// 返回稳定的公开X和Y，不暴露私有标量。
    /// </summary>
    internal override ReadOnlyMemory<byte> PublicKey => _publicKey;

    /// <summary>
    /// 生成当前曲线的新身份，任何公共坐标尺寸错误都释放尚未交付的私钥句柄。
    /// </summary>
    internal UaEccKeyExchange(UaEccSecurityPolicy policy) : base(policy)
    {
        _policy = policy;
        _key = ECDiffieHellman.Create(policy.Curve);
        try
        {
            var parameters = _key.ExportParameters(false);
            var coordinateLength = policy.NonceLength / 2;
            if (parameters.Q.X?.Length != coordinateLength || parameters.Q.Y?.Length != coordinateLength)
                throw new UaException(UaStatusCodes.BadNonceInvalid, "The local ECC provider returned a public key with an invalid coordinate length.");
            _publicKey = new byte[policy.NonceLength];
            parameters.Q.X.CopyTo(_publicKey, 0);
            parameters.Q.Y.CopyTo(_publicKey, coordinateLength);
        }
        catch
        {
            _key.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 严格验证完整曲线点后取得原始共享X，BCL错误统一为协议nonce拒绝。
    /// </summary>
    protected override byte[] Agree(ReadOnlySpan<byte> peerNonce)
    {
        using var peer = ReadPeerKey(peerNonce);
        try
        {
            using var peerPublicKey = peer.PublicKey;
            return _key.DeriveRawSecretAgreement(peerPublicKey);
        }
        catch (CryptographicException exception)
        {
            throw new UaException(UaStatusCodes.BadNonceInvalid, "The remote ECC point could not be used for key agreement.", exception);
        }
    }

    /// <summary>
    /// 定宽X和Y由BCL验证实际曲线点，拒绝SEC1前缀、短坐标、无穷点和反射本地公钥。
    /// </summary>
    private ECDiffieHellman ReadPeerKey(ReadOnlySpan<byte> nonce)
    {
        if (nonce.Length != _policy.NonceLength || CryptographicOperations.FixedTimeEquals(nonce, _publicKey))
            throw new UaException(UaStatusCodes.BadNonceInvalid, "The remote ECC nonce has an invalid length or repeats the local public key.");
        if (nonce.IndexOfAnyExcept((byte)0) < 0)
            throw new UaException(UaStatusCodes.BadNonceInvalid, "The remote ECC nonce is the point at infinity.");
        var coordinateLength = nonce.Length / 2;
        var parameters = new ECParameters
        {
            Curve = _policy.Curve,
            Q = new ECPoint { X = nonce[..coordinateLength].ToArray(), Y = nonce[coordinateLength..].ToArray() }
        };
        try
        {
            parameters.Validate();
            return ECDiffieHellman.Create(parameters);
        }
        catch (Exception exception) when (exception is CryptographicException or ArgumentException or PlatformNotSupportedException)
        {
            throw new UaException(UaStatusCodes.BadNonceInvalid, "The remote ECC nonce is not a valid point on the selected curve.", exception);
        }
    }

    /// <summary>
    /// 通用交换锁已经排空全部派生，此处只释放当前ECDH句柄。
    /// </summary>
    protected override void ReleaseKey() => _key.Dispose();
}
