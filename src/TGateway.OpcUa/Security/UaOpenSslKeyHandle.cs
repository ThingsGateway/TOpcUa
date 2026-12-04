using System;
using System.Runtime.Versioning;

using Microsoft.Win32.SafeHandles;

namespace TGateway.OpcUa;

/// <summary>
/// 独占OpenSSL EVP公私钥引用，关闭时由原生provider清除其中的私有指数。
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed class UaOpenSslKeyHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    /// <summary>
    /// 源生成封送器填充新返回的引用，失败产生的空句柄无需释放。
    /// </summary>
    public UaOpenSslKeyHandle() : base(true) { }

    /// <summary>
    /// 最后一个托管所有者退场后只减少当前EVP_PKEY引用，不释放其他交换的密钥。
    /// </summary>
    protected override bool ReleaseHandle()
    {
        UaOpenSslDhNative.ReleaseKey(handle);
        return true;
    }
}
