using System.Runtime.Versioning;

using Microsoft.Win32.SafeHandles;

namespace TGateway.OpcUa;

/// <summary>
/// 仅承载公开值的原生BIGNUM，生产私有指数不会进入此导入导出路径。
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed class UaOpenSslBigNumberHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    /// <summary>
    /// 接管OpenSSL新分配的公开大整数，空结果由调用方判为失败。
    /// </summary>
    public UaOpenSslBigNumberHandle() : base(true) { }

    /// <summary>
    /// 公共参数构造完成后释放当前大整数，不影响EVP已导入的独立副本。
    /// </summary>
    protected override bool ReleaseHandle()
    {
        UaOpenSslDhNative.ReleaseBigNumber(handle);
        return true;
    }
}
