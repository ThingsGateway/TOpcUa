using System.Runtime.Versioning;

using Microsoft.Win32.SafeHandles;

namespace TGateway.OpcUa;

/// <summary>
/// 构造公开域参数的短期builder，只在借用字符串与BIGNUM仍存活时转换或导入。
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed class UaOpenSslParameterBuilderHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    /// <summary>
    /// 源生成封送接管一次新建builder，不持有任何私有密钥材料。
    /// </summary>
    public UaOpenSslParameterBuilderHandle() : base(true) { }

    /// <summary>
    /// 转换和导入结束后释放builder本体，借用的公共输入仍由原调用方拥有。
    /// </summary>
    protected override bool ReleaseHandle()
    {
        UaOpenSslDhNative.ReleaseBuilder(handle);
        return true;
    }
}
