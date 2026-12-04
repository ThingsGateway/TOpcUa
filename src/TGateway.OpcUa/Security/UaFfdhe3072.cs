using System;
using System.Numerics;

namespace TGateway.OpcUa;

/// <summary>
/// RFC7919的固定FFDHE3072公开域；仅公开值校验使用BigInteger，私钥运算交给原生密码提供程序。
/// </summary>
internal static class UaFfdhe3072
{
    /// <summary>
    /// 公钥和原始共享秘密均编码为3072位无符号大端整数，不能按实际最高位裁短。
    /// </summary>
    internal const int PublicKeyLength = 384;

    /// <summary>
    /// 有限域生成元固定为二，不接受对端协商任意参数组。
    /// </summary>
    internal const byte Generator = 2;

    /// <summary>
    /// 标准公开素数来自RFC7919附录A.2；该数据不是任何端点的私钥或可变配置。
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
    /// 公开域字节仅初始化一次，外部只能借用只读视图，原生参数构包者复制到自有缓冲。
    /// </summary>
    private static readonly byte[] EncodedPrime = Convert.FromHexString(PrimeHex);

    /// <summary>
    /// 公开上界只在首次加载建立一次，输入值不执行模幂或其它私钥运算。
    /// </summary>
    private static readonly BigInteger Prime = new(EncodedPrime, isUnsigned: true, isBigEndian: true);

    /// <summary>
    /// 借出不可变标准素数，不能用网络参数替换当前域。
    /// </summary>
    internal static ReadOnlySpan<byte> Modulus => EncodedPrime;

    /// <summary>
    /// 在导入原生提供程序前拒绝错误长度、反射本地值及RFC规定范围外的0、1、p-1和p。
    /// </summary>
    internal static void ValidatePeer(ReadOnlySpan<byte> peer, ReadOnlySpan<byte> local)
    {
        if (peer.Length != PublicKeyLength || peer.SequenceEqual(local))
            throw new UaException(UaStatusCodes.BadNonceInvalid, "The FFDHE public value has an invalid length or repeats the local public key.");
        var value = new BigInteger(peer, isUnsigned: true, isBigEndian: true);
        if (value < Generator || value > Prime - Generator)
            throw new UaException(UaStatusCodes.BadNonceInvalid, "The FFDHE public value is outside the permitted group range.");
    }
}
