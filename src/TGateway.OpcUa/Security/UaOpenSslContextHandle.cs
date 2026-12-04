using System.Runtime.Versioning;

using Microsoft.Win32.SafeHandles;

namespace TGateway.OpcUa;

/// <summary>
/// 单次生成、导入或派生所独占的EVP上下文，不跨并发操作共享可变provider状态。
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed class UaOpenSslContextHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    /// <summary>
    /// 为源生成返回封送建立空所有者，随后立即检查实际native句柄。
    /// </summary>
    public UaOpenSslContextHandle() : base(true) { }

    /// <summary>
    /// 上下文自身拥有的provider引用随本次操作结束释放。
    /// </summary>
    protected override bool ReleaseHandle()
    {
        UaOpenSslDhNative.ReleaseContext(handle);
        return true;
    }
}
