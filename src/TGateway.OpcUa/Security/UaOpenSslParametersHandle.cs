using System.Runtime.Versioning;

using Microsoft.Win32.SafeHandles;

namespace TGateway.OpcUa;

/// <summary>
/// 参数builder产出的连续OSSL_PARAM内存，完成EVP公开密钥导入后整体释放。
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed class UaOpenSslParametersHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    /// <summary>
    /// 接管参数数组及其值缓冲，不使用单独释放每个字段的错误所有权。
    /// </summary>
    public UaOpenSslParametersHandle() : base(true) { }

    /// <summary>
    /// 交回完整参数分配，键名借用仍在调用方固定作用域内结束。
    /// </summary>
    protected override bool ReleaseHandle()
    {
        UaOpenSslDhNative.ReleaseParameters(handle);
        return true;
    }
}
