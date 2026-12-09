using System;
using System.Threading;
using System.Threading.Tasks;

using Opc.Ua;

using OfficialCertificate = Opc.Ua.Security.Certificates.Certificate;

namespace TGateway.OpcUa.InteropReference;

/// <summary>
/// 官方宿主独立使用公开身份处理器和固定验收凭据，测试密码超过传统格式自动切换边界。
/// </summary>
internal static class OfficialUserNames
{
    /// <summary>
    /// 由运行器固定身份维度，缺省批次继续验证匿名路径。
    /// </summary>
    internal static bool Enabled => Environment.GetEnvironmentVariable("OPCUA_INTEROP_IDENTITY") == "UserName";

    /// <summary>
    /// 只用于独立验收的固定用户名，不安装到生产配置或系统账户。
    /// </summary>
    internal const string UserName = "interop-operator";

    /// <summary>
    /// 长于六十四字节且包含多字节 UTF-8，官方处理器应自动使用 RSAEncryptedSecret。
    /// </summary>
    internal static ReadOnlySpan<byte> Password => "protocol-verification-0123456789-ABCDEFGHIJKLMNOPQRSTUVWXYZ-中文-password-65-boundary"u8;

    /// <summary>
    /// 官方高层 Session 自己完成身份选择、加密和激活，宿主只提供明确测试输入。
    /// </summary>
    internal static UserIdentity CreateIdentity()
    {
        return Enabled ? new UserIdentity(UserName, Password) : new UserIdentity();
    }

    /// <summary>
    /// 底层服务测试通过官方处理器构造令牌；None 密码另持有副本，避免清理处理器明文时改写待发送内容。
    /// </summary>
    internal static async Task<ExtensionObject> EncodeAsync(UserTokenPolicy policy, OfficialCertificate? receiver, ByteString nonce,
        string channelPolicyUri, IServiceMessageContext context, CancellationToken cancellationToken, bool incorrectPassword = false)
    {
        if (!Enabled)
            return new ExtensionObject(new AnonymousIdentityToken { PolicyId = policy.PolicyId });
        var handler = new UserNameIdentityTokenHandler(UserName, incorrectPassword ? "rejected-official-test-password"u8 : Password);
        handler.UpdatePolicy(policy);
        var effectivePolicy = string.IsNullOrEmpty(policy.SecurityPolicyUri) ? channelPolicyUri : policy.SecurityPolicyUri;
        try
        {
            await handler.EncryptAsync(receiver!, nonce.ToArray()!,
                effectivePolicy, context, ct: cancellationToken);
            if (effectivePolicy == SecurityPolicies.None && handler.Token is UserNameIdentityToken userName)
                userName.Password = userName.Password.Copy();
            Console.WriteLine("IdentityVerification: UserName; official token encryption completed.");
            return new ExtensionObject(handler.Token);
        }
        finally
        {
            if (handler.DecryptedPassword != null)
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(handler.DecryptedPassword);
        }
    }
}
