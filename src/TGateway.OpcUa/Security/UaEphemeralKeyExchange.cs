using System;
using System.Buffers.Binary;
using System.Security.Cryptography;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// ECDH和FFDHE共用的HKDF及秘密所有权，具体交换仅提供原始秘密并管理自己的原生私钥。
/// </summary>
internal abstract class UaEphemeralKeyExchange : IDisposable
{
    /// <summary>
    /// 同一原生私钥的调用和释放串行，双方向输出仍分别由Token拥有。
    /// </summary>
    private readonly object _gate = new();

    /// <summary>
    /// 固定生成计划决定标签、摘要和输出长度，不从对端公钥选择算法。
    /// </summary>
    private readonly UaEphemeralSecurityPolicy _policy;

    /// <summary>
    /// 关闭后拒绝所有派生入口，已借出的公开值仍保持稳定。
    /// </summary>
    private bool _disposed;

    /// <summary>
    /// 借用当前交换的完整公开值，不将可修改私钥材料交给调用方。
    /// </summary>
    internal abstract ReadOnlyMemory<byte> PublicKey { get; }

    /// <summary>
    /// 在建立真实私钥之前固定并验证平台能力，失败不会产生可公布的半成交换。
    /// </summary>
    protected UaEphemeralKeyExchange(UaEphemeralSecurityPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (!policy.IsSupported)
            throw new UaException(UaStatusCodes.BadSecurityPolicyRejected, "The selected ephemeral security policy is not supported by this platform.");
        _policy = policy;
    }

    /// <summary>
    /// 由具体原生提供程序产生固定宽度原始秘密，返回数组只有当前派生调用拥有。
    /// </summary>
    protected abstract byte[] Agree(ReadOnlySpan<byte> peer);

    /// <summary>
    /// 所属交换排空后释放原生私钥，不改变先前已发布的公钥副本。
    /// </summary>
    protected abstract void ReleaseKey();

    /// <summary>
    /// 全部输出及重叠约束先校验，增强续期异或完整前代IKM；只有两方向派生成功才转移新秘密。
    /// </summary>
    internal byte[]? DeriveKeys(ReadOnlySpan<byte> peerNonce, Span<byte> clientKeys, Span<byte> serverKeys,
        bool isClient, MessageSecurityMode mode, ReadOnlySpan<byte> previousSecret = default)
    {
        var length = _policy.KeyMaterialLength(mode);
        if (clientKeys.Length != length || serverKeys.Length != length)
            throw new ArgumentException("The derived key buffers do not match the selected message mode.");
        if (clientKeys.Overlaps(serverKeys) || peerNonce.Overlaps(clientKeys) || peerNonce.Overlaps(serverKeys)
            || PublicKey.Span.Overlaps(clientKeys) || PublicKey.Span.Overlaps(serverKeys)
            || previousSecret.Overlaps(clientKeys) || previousSecret.Overlaps(serverKeys))
            throw new ArgumentException("Public values, preceding secrets and derived key buffers must not overlap.");
        if (!previousSecret.IsEmpty && (!_policy.AuthenticatedEncryption || previousSecret.Length != _policy.SharedSecretLength))
            throw new ArgumentException("The preceding input key material has an invalid policy or length.");
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var secret = Agree(peerNonce);
            var retained = false;
            try
            {
                if (secret.Length != _policy.SharedSecretLength)
                    throw new UaException(UaStatusCodes.BadNonceInvalid, "The key agreement provider returned an incomplete raw secret.");
                for (var index = 0; index < previousSecret.Length; index++)
                    secret[index] ^= previousSecret[index];
                if (isClient)
                {
                    DeriveDirection(secret, PublicKey.Span, peerNonce, "opcua-client"u8, clientKeys);
                    DeriveDirection(secret, peerNonce, PublicKey.Span, "opcua-server"u8, serverKeys);
                }
                else
                {
                    DeriveDirection(secret, peerNonce, PublicKey.Span, "opcua-client"u8, clientKeys);
                    DeriveDirection(secret, PublicKey.Span, peerNonce, "opcua-server"u8, serverKeys);
                }
                retained = _policy.AuthenticatedEncryption;
                return retained ? secret : null;
            }
            catch
            {
                CryptographicOperations.ZeroMemory(clientKeys);
                CryptographicOperations.ZeroMemory(serverKeys);
                throw;
            }
            finally
            {
                if (!retained) CryptographicOperations.ZeroMemory(secret);
            }
        }
    }

    /// <summary>
    /// 用户密码封装只派生独立opcua-secret材料，不能链接通道前代IKM或复用通道标签。
    /// </summary>
    internal void DeriveSecretKey(ReadOnlySpan<byte> peerNonce, Span<byte> destination, bool forDecryption)
    {
        if (destination.Length != _policy.EncryptionKeyLength + _policy.InitializationVectorLength)
            throw new ArgumentException("The encrypted secret key buffer has an invalid length.");
        if (peerNonce.Overlaps(destination) || PublicKey.Span.Overlaps(destination))
            throw new ArgumentException("Public values and encrypted secret key buffers must not overlap.");
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var secret = Agree(peerNonce);
            try
            {
                if (secret.Length != _policy.SharedSecretLength)
                    throw new UaException(UaStatusCodes.BadNonceInvalid, "The key agreement provider returned an incomplete raw secret.");
                if (forDecryption) DeriveDirection(secret, peerNonce, PublicKey.Span, "opcua-secret"u8, destination);
                else DeriveDirection(secret, PublicKey.Span, peerNonce, "opcua-secret"u8, destination);
            }
            catch
            {
                CryptographicOperations.ZeroMemory(destination);
                throw;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(secret);
            }
        }
    }

    /// <summary>
    /// salt和info均为UInt16LE(L)、方向标签和两份完整nonce；单次有界栈缓冲不逃逸到调用外部。
    /// </summary>
    private void DeriveDirection(ReadOnlySpan<byte> secret, ReadOnlySpan<byte> first, ReadOnlySpan<byte> second,
        ReadOnlySpan<byte> label, Span<byte> destination)
    {
        Span<byte> context = stackalloc byte[sizeof(ushort) + label.Length + first.Length + second.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(context, checked((ushort)destination.Length));
        label.CopyTo(context[sizeof(ushort)..]);
        first.CopyTo(context[(sizeof(ushort) + label.Length)..]);
        second.CopyTo(context[(sizeof(ushort) + label.Length + first.Length)..]);
        HKDF.DeriveKey(_policy.SignatureHash, secret, destination, context, context);
    }

    /// <summary>
    /// 释放排在在途原生派生之后，重复调用不会再次释放私钥句柄。
    /// </summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            ReleaseKey();
        }
    }
}
