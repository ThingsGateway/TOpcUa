using System;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 一代单方向派生材料及其CBC实例；所属通道串行使用，退场时一并清除秘密和密码句柄。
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
    /// 保留本代的密钥和初始向量，以便提供程序失败后重新创建初始状态。
    /// </summary>
    private readonly Aes? _algorithm;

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
    /// 接管已经派生完毕的材料，只为CBC加密模式创建可复用密码实例。
    /// </summary>
    internal UaSymmetricKeys(byte[] material, UaSecurityPolicy policy, MessageSecurityMode mode, bool receiving)
    {
        Material = material;
        _policy = policy;
        _receiving = receiving;
        if (mode != MessageSecurityMode.SignAndEncrypt || policy.AuthenticatedEncryption)
            return;
        _algorithm = Aes.Create();
        try
        {
            _algorithm.Mode = CipherMode.CBC;
            _algorithm.Padding = PaddingMode.None;
            _algorithm.SetKey(material.AsSpan(policy.SignatureKeyLength, policy.EncryptionKeyLength));
            _algorithm.IV = material.AsSpan(policy.SignatureKeyLength + policy.EncryptionKeyLength,
                policy.InitializationVectorLength).ToArray();
            _transform = CreateTransform();
        }
        catch
        {
            Dispose();
            throw;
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
        => _receiving ? _algorithm!.CreateDecryptor() : _algorithm!.CreateEncryptor();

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
