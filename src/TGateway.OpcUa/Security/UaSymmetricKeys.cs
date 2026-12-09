using System;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 一代单方向派生材料及其密码实例；所属通道串行使用，退场时一并清除秘密和密码句柄。
/// </summary>
internal sealed class UaSymmetricKeys : IDisposable
{
    /// <summary>
    /// 密钥布局来自连接固定的生成策略，CBC与AEAD不共享密码实例。
    /// </summary>
    private readonly UaSecurityPolicy _policy;

    /// <summary>
    /// 接收方向只解密，发送方向只加密，两个方向保持独立CBC状态。
    /// </summary>
    private readonly bool _receiving;

    /// <summary>
    /// 本代固定一个 CBC 或 AEAD 提供程序。CBC 另持有单方向变换，以便处理完成后重置初始向量。
    /// </summary>
    private readonly IDisposable? _algorithm;

    /// <summary>
    /// 每次完成后重置到初始向量的单方向实例，失败后立即丢弃。
    /// </summary>
    private ICryptoTransform? _transform;

    /// <summary>
    /// 材料清除后拒绝再次加解密，重复释放不重复操作原生句柄。
    /// </summary>
    private bool _disposed;

    /// <summary>
    /// 当前对象独占的完整派生材料，签名和AEAD仅在所属方向许可内借用。
    /// </summary>
    internal byte[] Material { get; }

    /// <summary>
    /// 接管派生材料，AEAD 的签名与加密模式均按本代密钥导入一次；CBC 加密使用本方向变换。
    /// </summary>
    internal UaSymmetricKeys(byte[] material, UaSecurityPolicy policy, MessageSecurityMode mode, bool receiving)
    {
        Material = material;
        _policy = policy;
        _receiving = receiving;
        try
        {
            if (policy is UaEphemeralSecurityPolicy { AuthenticatedEncryption: true } ephemeral)
            {
                var key = material.AsSpan(0, policy.EncryptionKeyLength);
                _algorithm = ephemeral.UsesChaCha ? new ChaCha20Poly1305(key) : new AesGcm(key, policy.SignatureLength);
                return;
            }
            if (mode != MessageSecurityMode.SignAndEncrypt) return;
            var aes = Aes.Create();
            _algorithm = aes;
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.None;
            aes.SetKey(material.AsSpan(policy.SignatureKeyLength, policy.EncryptionKeyLength));
            aes.IV = material.AsSpan(policy.SignatureKeyLength + policy.EncryptionKeyLength,
                policy.InitializationVectorLength).ToArray();
            _transform = CreateTransform();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>发送许可内使用本代私有密码实例，每帧的 nonce 和认证头由通道独立提供。</summary>
    internal void EncryptAuthenticated(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> plaintext, Span<byte> ciphertext,
        Span<byte> tag, ReadOnlySpan<byte> associatedData)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_algorithm is AesGcm aes)
            aes.Encrypt(nonce, plaintext, ciphertext, tag, associatedData);
        else
            ((ChaCha20Poly1305)_algorithm!).Encrypt(nonce, plaintext, ciphertext, tag, associatedData);
    }

    /// <summary>接收许可内验证本帧，认证失败时清零目标并保留本代处理后续消息的资格。</summary>
    internal void DecryptAuthenticated(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> ciphertext, ReadOnlySpan<byte> tag,
        Span<byte> plaintext, ReadOnlySpan<byte> associatedData)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        try
        {
            if (_algorithm is AesGcm aes)
                aes.Decrypt(nonce, ciphertext, tag, plaintext, associatedData);
            else
                ((ChaCha20Poly1305)_algorithm!).Decrypt(nonce, ciphertext, tag, plaintext, associatedData);
        }
        catch (CryptographicException exception)
        {
            CryptographicOperations.ZeroMemory(plaintext);
            throw new UaException(UaStatusCodes.BadSecurityChecksFailed, "The AEAD authentication tag is invalid.", exception);
        }
    }

    /// <summary>
    /// 原位处理完整CBC块并重置链状态，每个UA帧都从本代初始向量开始。
    /// </summary>
    internal void TransformCbc(Memory<byte> data)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!MemoryMarshal.TryGetArray((ReadOnlyMemory<byte>)data, out var storage))
        {
            var key = Material.AsSpan(_policy.SignatureKeyLength, _policy.EncryptionKeyLength);
            var iv = Material.AsSpan(_policy.SignatureKeyLength + _policy.EncryptionKeyLength, _policy.InitializationVectorLength);
            if (_receiving)
                UaCbcCryptography.Decrypt(key, iv, data.Span, data.Span, _policy);
            else
                UaCbcCryptography.Encrypt(key, iv, data.Span, data.Span, _policy);
            return;
        }
        var transform = _transform ??= CreateTransform();
        try
        {
            var written = transform.TransformBlock(storage.Array!, storage.Offset, storage.Count, storage.Array!, storage.Offset);
            if (written != storage.Count)
                throw new CryptographicException("The CBC transform did not process the complete message.");
            transform.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        }
        catch
        {
            _transform = null;
            transform.Dispose();
            CryptographicOperations.ZeroMemory(data.Span);
            throw;
        }
        if (!transform.CanReuseTransform)
        {
            _transform = null;
            transform.Dispose();
        }
    }

    /// <summary>
    /// 使用未改变的本代密钥和初始向量重建方向固定的密码实例。
    /// </summary>
    private ICryptoTransform CreateTransform()
        => _receiving ? ((Aes)_algorithm!).CreateDecryptor() : ((Aes)_algorithm!).CreateEncryptor();

    /// <summary>
    /// 所属通道双方向排空后释放密码资源并清零材料。
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _transform?.Dispose();
        _transform = null;
        _algorithm?.Dispose();
        CryptographicOperations.ZeroMemory(Material);
    }
}
