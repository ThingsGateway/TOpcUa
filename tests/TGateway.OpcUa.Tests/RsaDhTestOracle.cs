using System;
using System.Buffers.Binary;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 依据RFC7919和RFC5869独立计算测试预期，仅对公开值平方，不调用产品派生或取得其私有指数。
/// </summary>
internal static class RsaDhTestOracle
{
    /// <summary>
    /// RFC7919附录A.2的标准公开值及原始秘密宽度，不从产品计划读取期望尺寸。
    /// </summary>
    internal const int PublicKeyLength = 384;

    /// <summary>
    /// 测试远端只使用公开指数二，因此对应公钥为四，共享值由本地公钥平方直接求得。
    /// </summary>
    private const int KnownPublicExponent = 2;

    /// <summary>
    /// 独立的RFC7919附录A.2标准公开域数据，避免产品使用错误域时往返测试仍自洽。
    /// </summary>
    private const string PrimeHex =
        "FFFFFFFFFFFFFFFFADF85458A2BB4A9AAFDC5620273D3CF1D8B9C583CE2D3695" +
        "A9E13641146433FBCC939DCE249B3EF97D2FE363630C75D8F681B202AEC4617A" +
        "D3DF1ED5D5FD65612433F51F5F066ED0856365553DED1AF3B557135E7F57C935" +
        "984F0C70E0E68B77E2A689DAF3EFE8721DF158A136ADE73530ACCA4F483A797A" +
        "BC0AB182B324FB61D108A94BB2C8E3FBB96ADAB760D7F4681D4F42A3DE394DF4" +
        "AE56EDE76372BB190B07A7C8EE0A6D709E02FCE1CDF7E2ECC03404CD28342F61" +
        "9172FE9CE98583FF8E4F1232EEF28183C3FE3B1B4C6FAD733BB5FCBC2EC22005" +
        "C58EF1837D1683B2C6F34A26C1B2EFFA886B4238611FCFDCDE355B3B6519035B" +
        "BC34F4DEF99C023861B46FC9D6E6C9077AD91D2691F7F7EE598CB0FAC186D91C" +
        "AEFE130985139270B4130C93BC437944F4FD4452E2D74DD364F2E21E71F54BFF" +
        "5CAE82AB9C9DF69EE86D2BC522363A0DABC521979B0DEADA1DBF9A42D5C4484E" +
        "0ABCD06BFA53DDEF3C1B20EE3FD59D7C25E41D2B66C62E37FFFFFFFFFFFFFFFF";

    /// <summary>
    /// 标准公开素数单独用于预期算术和非法邻界，不依赖产品的域常量。
    /// </summary>
    internal static BigInteger Prime { get; } = new(Convert.FromHexString(PrimeHex), isUnsigned: true, isBigEndian: true);

    /// <summary>
    /// 每次取得独立远端公开数组，以便测试修改输入和所有权边界。
    /// </summary>
    internal static byte[] PeerPublicKey
    {
        get
        {
            var peer = new byte[PublicKeyLength];
            peer[^1] = KnownPublicExponent * KnownPublicExponent;
            return peer;
        }
    }

    /// <summary>
    /// 定宽大端值以左侧零补齐，包含有效前导零的原始秘密不能变成变长BigInteger编码。
    /// </summary>
    internal static byte[] Encode(BigInteger value)
    {
        var result = new byte[PublicKeyLength];
        var bytes = value.ToByteArray(isUnsigned: true, isBigEndian: true);
        bytes.CopyTo(result, result.Length - bytes.Length);
        return result;
    }

    /// <summary>
    /// 已知远端指数二时共享秘密等于本地公开值平方，此处没有本地私钥运算。
    /// </summary>
    internal static byte[] SharedSecret(ReadOnlySpan<byte> local)
        => Encode(BigInteger.ModPow(new BigInteger(local, isUnsigned: true, isBigEndian: true), KnownPublicExponent, Prime));

    /// <summary>
    /// 手工extract和expand以相同上下文作salt和info，显式验证方向标签及UInt16LE字节长度。
    /// </summary>
    internal static byte[] Derive(byte[] secret, ReadOnlySpan<byte> label, ReadOnlySpan<byte> first,
        ReadOnlySpan<byte> second, int length)
    {
        var context = new byte[sizeof(ushort) + label.Length + first.Length + second.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(context, checked((ushort)length));
        label.CopyTo(context.AsSpan(sizeof(ushort)));
        first.CopyTo(context.AsSpan(sizeof(ushort) + label.Length));
        second.CopyTo(context.AsSpan(sizeof(ushort) + label.Length + first.Length));
        using var extract = new HMACSHA256(context);
        var prk = extract.ComputeHash(secret);
        var previous = Array.Empty<byte>();
        try
        {
            using var expand = new HMACSHA256(prk);
            var result = new byte[length];
            byte blockIndex = 1;
            for (var offset = 0; offset < length;)
            {
                var block = expand.ComputeHash(previous.Concat(context).Append(blockIndex++).ToArray());
                CryptographicOperations.ZeroMemory(previous);
                previous = block;
                var count = Math.Min(block.Length, length - offset);
                block.AsSpan(0, count).CopyTo(result.AsSpan(offset));
                offset += count;
            }
            return result;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(prk);
            CryptographicOperations.ZeroMemory(previous);
        }
    }
}
