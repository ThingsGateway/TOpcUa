using System;
using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace TGateway.OpcUa;

/// <summary>
/// Linux OpenSSL3 provider独占的FFDHE3072临时私钥，托管层只接触公钥和定宽原始共享秘密。
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed unsafe class UaOpenSslDhKey : IUaFfdheKey
{
    /// <summary>
    /// OpenSSL的RFC7919标准组名，不接受对端选择或替换域。
    /// </summary>
    private const string GroupName = "ffdhe3072";

    /// <summary>
    /// 本交换独占的provider私钥引用，失败及关闭后不再允许使用。
    /// </summary>
    private readonly UaOpenSslKeyHandle _key;

    /// <summary>
    /// 生成后固定的大端公开值，不借用原生可变BIGNUM内存。
    /// </summary>
    private readonly byte[] _publicKey;

    /// <summary>
    /// 同一私钥派生与释放串行，迟到调用不能越过关闭边界。
    /// </summary>
    private readonly object _gate = new();

    /// <summary>
    /// 当前私钥生命周期标记，公开值在释放后仍然稳定。
    /// </summary>
    private bool _disposed;

    /// <summary>
    /// 借用完整384字节公钥；需要独立线上所有权的调用方自行复制。
    /// </summary>
    public ReadOnlyMemory<byte> PublicKey => _publicKey;

    /// <summary>
    /// 通过EVP命名组创建原生私钥，实际组名、公开值和宽度通过后才交付完整实例。
    /// </summary>
    internal UaOpenSslDhKey()
    {
        using var context = UaOpenSslDhNative.CreateContext(0, "DH", 0);
        Check(!context.IsInvalid, "OpenSSL could not create the DH generation context.");
        Check(UaOpenSslDhNative.InitializeGeneration(context) > 0, "OpenSSL could not initialize DH generation.");
        Check(UaOpenSslDhNative.SetGroup(context, GroupName) > 0, "OpenSSL could not select FFDHE3072.");
        var status = UaOpenSslDhNative.Generate(context, out _key);
        try
        {
            Check(status > 0 && !_key.IsInvalid, "OpenSSL could not generate the FFDHE3072 key.");
            Span<byte> group = stackalloc byte[32];
            fixed (byte* output = group)
            {
                Check(UaOpenSslDhNative.GetGroup(_key, output, (nuint)group.Length, out var written) > 0
                    && written == (nuint)"ffdhe3072"u8.Length && group[..(int)written].SequenceEqual("ffdhe3072"u8),
                    "OpenSSL returned an unexpected DH domain.");
            }
            status = UaOpenSslDhNative.GetPublicValue(_key, "pub", out var publicValue);
            using (publicValue)
            {
                Check(status > 0 && !publicValue.IsInvalid, "OpenSSL did not return a DH public value.");
                _publicKey = new byte[UaFfdhe3072.PublicKeyLength];
                fixed (byte* output = _publicKey)
                    Check(UaOpenSslDhNative.WriteBigEndian(publicValue, output, _publicKey.Length) == _publicKey.Length,
                        "OpenSSL returned an invalid DH public value length.");
            }
            UaFfdhe3072.ValidatePeer(_publicKey, default);
        }
        catch
        {
            _key.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 先验证公开边界及反射，再让provider核对对端密钥并产生完整定宽大端秘密。
    /// </summary>
    public byte[] Agree(ReadOnlySpan<byte> peer)
    {
        UaFfdhe3072.ValidatePeer(peer, _publicKey);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var remote = CreatePeer(peer);
            using var context = UaOpenSslDhNative.CreateKeyContext(0, _key, 0);
            Check(!context.IsInvalid, "OpenSSL could not create the DH derivation context.");
            Check(UaOpenSslDhNative.InitializeDerivation(context) > 0, "OpenSSL could not initialize DH derivation.");
            Check(UaOpenSslDhNative.SetPeer(context, remote) > 0, "OpenSSL rejected the DH peer key.");
            Check(UaOpenSslDhNative.SetPadding(context, 1) > 0, "OpenSSL could not enable fixed-width DH output.");
            var result = new byte[UaFfdhe3072.PublicKeyLength];
            try
            {
                var written = (nuint)result.Length;
                fixed (byte* output = result)
                    Check(UaOpenSslDhNative.Derive(context, output, ref written) > 0 && written == (nuint)result.Length,
                        "OpenSSL returned an incomplete raw DH secret.");
                return result;
            }
            catch
            {
                CryptographicOperations.ZeroMemory(result);
                throw;
            }
        }
    }

    /// <summary>
    /// 参数builder借用的全部UTF8键名、组名与公开BIGNUM在转换及fromdata结束前保持存活。
    /// </summary>
    private static UaOpenSslKeyHandle CreatePeer(ReadOnlySpan<byte> peer)
    {
        fixed (byte* input = peer)
        fixed (byte* groupName = "group\0"u8)
        fixed (byte* groupValue = "ffdhe3072\0"u8)
        fixed (byte* publicName = "pub\0"u8)
        {
            using var number = UaOpenSslDhNative.ReadBigEndian(input, peer.Length, 0);
            Check(!number.IsInvalid, "OpenSSL could not import the DH public integer.");
            using var builder = UaOpenSslDhNative.CreateBuilder();
            Check(!builder.IsInvalid, "OpenSSL could not allocate DH public parameters.");
            Check(UaOpenSslDhNative.AddGroup(builder, groupName, groupValue, 0) > 0
                && UaOpenSslDhNative.AddPublicValue(builder, publicName, number) > 0,
                "OpenSSL could not build the DH public parameters.");
            using var parameters = UaOpenSslDhNative.BuildParameters(builder);
            Check(!parameters.IsInvalid, "OpenSSL could not materialize DH public parameters.");
            using var context = UaOpenSslDhNative.CreateContext(0, "DH", 0);
            Check(!context.IsInvalid, "OpenSSL could not create the DH import context.");
            Check(UaOpenSslDhNative.InitializeImport(context) > 0, "OpenSSL could not initialize DH public key import.");
            var status = UaOpenSslDhNative.ImportPublicKey(context, out var remote, UaOpenSslDhNative.PublicKeySelection, parameters);
            try
            {
                Check(status > 0 && !remote.IsInvalid, "OpenSSL could not import the DH peer key.");
                return remote;
            }
            catch
            {
                remote.Dispose();
                throw;
            }
        }
    }

    /// <summary>
    /// 原生失败不能被空句柄或零值秘密掩盖，保留准确失败步骤用于运行诊断。
    /// </summary>
    private static void Check(bool success, string message)
    {
        if (!success) throw new CryptographicException(message);
    }

    /// <summary>
    /// 等待当前私钥派生退出再释放，重复关闭不会再次减少原生引用。
    /// </summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _key.Dispose();
        }
    }
}
