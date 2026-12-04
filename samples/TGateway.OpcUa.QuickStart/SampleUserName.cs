using System;
using System.Security.Cryptography;

namespace TGateway.OpcUa.QuickStart;

/// <summary>
/// 公开演示凭据的所有者，客户端连接退出后清零自己的密码；实际账户验证由宿主实现。
/// </summary>
internal sealed class SampleUserName : IDisposable
{
    /// <summary>
    /// 示例用户名由两侧明确约定，不将应用证书名称当作用户身份。
    /// </summary>
    private const string UserName = "demo-operator";

    /// <summary>
    /// 当前示例拥有的可清除密码缓冲，不能在会话建立期间修改。
    /// </summary>
    private readonly byte[] _password = "demo-username-credential-中文-password"u8.ToArray();

    /// <summary>
    /// 客户端借用本实例密码直到连接结束，密码不写入命令行或诊断输出。
    /// </summary>
    internal UaUserNameIdentity ClientIdentity { get; }

    /// <summary>
    /// 将公开演示用户名与当前实例独占缓冲绑定，不要求生产宿主持有不可清除的密码字符串。
    /// </summary>
    internal SampleUserName()
    {
        ClientIdentity = new UaUserNameIdentity { UserName = UserName, PasswordUtf8 = _password };
    }

    /// <summary>
    /// 服务端仅同步借用已解密密码，示例核对完整 UTF-8 字节，不保存请求或密码副本。
    /// </summary>
    internal static bool Validate(string name, ReadOnlySpan<byte> password)
    {
        return name == UserName && CryptographicOperations.FixedTimeEquals(password, "demo-username-credential-中文-password"u8);
    }

    /// <summary>
    /// 调用方必须先结束客户端使用，再释放演示凭据所有者。
    /// </summary>
    public void Dispose()
    {
        CryptographicOperations.ZeroMemory(_password);
    }
}
