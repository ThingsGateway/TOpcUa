using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace TGateway.OpcUa;

/// <summary>
/// OpenSSL3 EVP的编译期原生绑定，只暴露固定域生成、公开参数导入及原始秘密派生所需入口。
/// </summary>
[SupportedOSPlatform("linux")]
internal static unsafe partial class UaOpenSslDhNative
{
    /// <summary>
    /// Linux部署使用OpenSSL3的稳定SONAME，不加载用户目录或通过运行时反射生成调用桩。
    /// </summary>
    private const string Library = "libcrypto.so.3";

    /// <summary>
    /// EVP公开密钥选择由公开值、域参数及其他参数位组成，明确排除私有值选择位。
    /// </summary>
    internal const int PublicKeySelection = SelectPublicValue | SelectDomainParameters | SelectOtherParameters;

    /// <summary>
    /// OpenSSL keymgmt公开值选择位，导入对端时不允许提供私有指数。
    /// </summary>
    private const int SelectPublicValue = 1 << 1;

    /// <summary>
    /// 显式选择命名组域参数，不能从不可信公开值自动推断域。
    /// </summary>
    private const int SelectDomainParameters = 1 << 2;

    /// <summary>
    /// EVP公开密钥合同包含的其他公开参数选择位。
    /// </summary>
    private const int SelectOtherParameters = 1 << 7;

    /// <summary>
    /// 按显式算法名创建独立生成或导入上下文，属性查询为空时遵循宿主已有provider配置。
    /// </summary>
    [LibraryImport(Library, EntryPoint = "EVP_PKEY_CTX_new_from_name", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial UaOpenSslContextHandle CreateContext(nint libraryContext, string algorithm, nint properties);

    /// <summary>
    /// 派生上下文独立借用当前EVP密钥引用，SafeHandle贯穿原生调用。
    /// </summary>
    [LibraryImport(Library, EntryPoint = "EVP_PKEY_CTX_new_from_pkey")]
    internal static partial UaOpenSslContextHandle CreateKeyContext(nint libraryContext, UaOpenSslKeyHandle key, nint properties);

    /// <summary>
    /// 生成前固定上下文用途，不允许把参数导入状态误作私钥生成状态。
    /// </summary>
    [LibraryImport(Library, EntryPoint = "EVP_PKEY_keygen_init")]
    internal static partial int InitializeGeneration(UaOpenSslContextHandle context);

    /// <summary>
    /// 设置标准命名组，native在调用内消费UTF8名称，不保存托管临时字符串指针。
    /// </summary>
    [LibraryImport(Library, EntryPoint = "EVP_PKEY_CTX_set_group_name", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int SetGroup(UaOpenSslContextHandle context, string group);

    /// <summary>
    /// 原生provider生成并拥有私有指数，失败时out引用也由调用者释放。
    /// </summary>
    [LibraryImport(Library, EntryPoint = "EVP_PKEY_generate")]
    internal static partial int Generate(UaOpenSslContextHandle context, out UaOpenSslKeyHandle key);

    /// <summary>
    /// 读取实际生成组名以验证提供程序没有替换固定FFDHE域。
    /// </summary>
    [LibraryImport(Library, EntryPoint = "EVP_PKEY_get_group_name")]
    internal static partial int GetGroup(UaOpenSslKeyHandle key, byte* name, nuint capacity, out nuint written);

    /// <summary>
    /// 仅查询明确命名的公开参数，返回的BIGNUM引用有独立释放义务。
    /// </summary>
    [LibraryImport(Library, EntryPoint = "EVP_PKEY_get_bn_param", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int GetPublicValue(UaOpenSslKeyHandle key, string name, out UaOpenSslBigNumberHandle number);

    /// <summary>
    /// 将公开大整数按定宽大端直接写入最终公钥缓冲，前导零由原生补齐。
    /// </summary>
    [LibraryImport(Library, EntryPoint = "BN_bn2binpad")]
    internal static partial int WriteBigEndian(UaOpenSslBigNumberHandle number, byte* output, int length);

    /// <summary>
    /// 从验证后的大端对端公钥创建公开BIGNUM，不传入现有可变大整数所有权。
    /// </summary>
    [LibraryImport(Library, EntryPoint = "BN_bin2bn")]
    internal static partial UaOpenSslBigNumberHandle ReadBigEndian(byte* input, int length, nint existing);

    /// <summary>
    /// 导入公开密钥前创建短期参数builder，禁止共享其可变状态。
    /// </summary>
    [LibraryImport(Library, EntryPoint = "OSSL_PARAM_BLD_new")]
    internal static partial UaOpenSslParameterBuilderHandle CreateBuilder();

    /// <summary>
    /// builder借用键名和组名指针，调用方必须固定并保持到完整导入结束。
    /// </summary>
    [LibraryImport(Library, EntryPoint = "OSSL_PARAM_BLD_push_utf8_string")]
    internal static partial int AddGroup(UaOpenSslParameterBuilderHandle builder, byte* name, byte* value, nuint length);

    /// <summary>
    /// builder借用公开BIGNUM直至参数转换结束，不转移或接触私有指数。
    /// </summary>
    [LibraryImport(Library, EntryPoint = "OSSL_PARAM_BLD_push_BN")]
    internal static partial int AddPublicValue(UaOpenSslParameterBuilderHandle builder, byte* name, UaOpenSslBigNumberHandle number);

    /// <summary>
    /// 一次产出连续参数分配，公开数值在其中复制，释放使用OSSL_PARAM_free。
    /// </summary>
    [LibraryImport(Library, EntryPoint = "OSSL_PARAM_BLD_to_param")]
    internal static partial UaOpenSslParametersHandle BuildParameters(UaOpenSslParameterBuilderHandle builder);

    /// <summary>
    /// 固定导入上下文用途，仅允许后继fromdata建立对端公开密钥。
    /// </summary>
    [LibraryImport(Library, EntryPoint = "EVP_PKEY_fromdata_init")]
    internal static partial int InitializeImport(UaOpenSslContextHandle context);

    /// <summary>
    /// 参数导入产生独占对端EVP引用，selection不包含私有密钥位。
    /// </summary>
    [LibraryImport(Library, EntryPoint = "EVP_PKEY_fromdata")]
    internal static partial int ImportPublicKey(UaOpenSslContextHandle context, out UaOpenSslKeyHandle key,
        int selection, UaOpenSslParametersHandle parameters);

    /// <summary>
    /// 固定原始秘密派生用途，不启用任何provider内部KDF。
    /// </summary>
    [LibraryImport(Library, EntryPoint = "EVP_PKEY_derive_init")]
    internal static partial int InitializeDerivation(UaOpenSslContextHandle context);

    /// <summary>
    /// 原生provider同时核对组及对端公开值，托管边界校验不能代替原生密钥校验。
    /// </summary>
    [LibraryImport(Library, EntryPoint = "EVP_PKEY_derive_set_peer")]
    internal static partial int SetPeer(UaOpenSslContextHandle context, UaOpenSslKeyHandle peer);

    /// <summary>
    /// DH原始秘密必须保留前导零，固定为完整模数宽度再交付协议HKDF。
    /// </summary>
    [LibraryImport(Library, EntryPoint = "EVP_PKEY_CTX_set_dh_pad")]
    internal static partial int SetPadding(UaOpenSslContextHandle context, int enabled);

    /// <summary>
    /// 输出长度以native size_t传递，写入只发生在当前调用独占的固定数组内。
    /// </summary>
    [LibraryImport(Library, EntryPoint = "EVP_PKEY_derive")]
    internal static partial int Derive(UaOpenSslContextHandle context, byte* output, ref nuint length);

    /// <summary>
    /// EVP引用归零后由provider清除私有密钥，释放函数不抛出托管异常。
    /// </summary>
    [LibraryImport(Library, EntryPoint = "EVP_PKEY_free")]
    internal static partial void ReleaseKey(nint key);

    /// <summary>
    /// 释放当前操作上下文及其持有的provider引用。
    /// </summary>
    [LibraryImport(Library, EntryPoint = "EVP_PKEY_CTX_free")]
    internal static partial void ReleaseContext(nint context);

    /// <summary>
    /// 释放仅包含公开参数的大整数，不接管任何借用的EVP私钥。
    /// </summary>
    [LibraryImport(Library, EntryPoint = "BN_free")]
    internal static partial void ReleaseBigNumber(nint number);

    /// <summary>
    /// builder释放不代替转换后参数数组的独立释放。
    /// </summary>
    [LibraryImport(Library, EntryPoint = "OSSL_PARAM_BLD_free")]
    internal static partial void ReleaseBuilder(nint builder);

    /// <summary>
    /// 整体释放连续OSSL_PARAM及其附属值缓冲。
    /// </summary>
    [LibraryImport(Library, EntryPoint = "OSSL_PARAM_free")]
    internal static partial void ReleaseParameters(nint parameters);
}
