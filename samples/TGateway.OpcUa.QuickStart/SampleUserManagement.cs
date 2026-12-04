using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.QuickStart;

/// <summary>独立Part18示例通过真实加密会话管理账户、显式首次改密及准确业务角色，不使用网关账户系统。</summary>
internal static class SampleUserManagement
{
    /// <summary>示例明确公开的演示密码，不作为库的默认账户或默认部署配置。</summary>
    private const string InitialPassword = "demo-user-initial-password", NextPassword = "demo-user-changed-password";
    /// <summary>受角色控制的业务节点用稳定应用身份，标准节点全部采用源生成具名常量。</summary>
    private static readonly UaNodeId Signal = new("UserManagement.Signal", 1);

    /// <summary>服务器显式初始化管理员；四个标准方法与重新激活后的业务读取都通过公开客户端执行。</summary>
    internal static async Task RunAsync(string endpoint, SampleSecurity clientSecurity, SampleSecurity serverSecurity, CancellationToken token)
    {
        using var administrator = new SampleUserName(); await using var server = serverSecurity.CreateServer();
        var managed = server.EnableUserManagement(); var adminName = administrator.ClientIdentity.UserName;
        managed.AddUser(adminName, Encoding.UTF8.GetString(administrator.ClientIdentity.PasswordUtf8.Span));
        server.Roles.AddIdentity(UaRoleIds.SecurityAdmin, new() { CriteriaType = IdentityCriteriaType.UserName, Criteria = adminName });
        server.Roles.AddIdentity(UaRoleIds.Observer, new() { CriteriaType = IdentityCriteriaType.UserName, Criteria = "production-user" });
        server.AddressSpace.AddNode(new(Signal, NodeClass.Variable, new(1, "Signal"), new("Signal"), UaNodeIds.Int32, new(UaVariant.FromInt32(42)),
            options: new() { RolePermissions = new[] { new RolePermissionType { RoleId = UaRoleIds.Observer, Permissions = PermissionType.Browse | PermissionType.Read } } }));
        server.AddressSpace.AddReference(UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, Signal); await server.StartAsync(endpoint, token);
        await using var admin = clientSecurity.CreateClient(administrator.ClientIdentity); await Open(admin, endpoint, token); var users = new UaUserManagementClient(admin);
        await users.AddUserAsync("production-user", InitialPassword, UserConfigurationMask.MustChangePassword, "Production observer", token);
        var initial = Encoding.UTF8.GetBytes(InitialPassword); var changed = Encoding.UTF8.GetBytes(NextPassword);
        try
        {
            await using var restricted = clientSecurity.CreateClient(new() { UserName = "production-user", PasswordUtf8 = initial }); await Open(restricted, endpoint, token);
            if (restricted.SessionActivationStatus != UaStatusCodes.GoodPasswordChangeRequired) throw new InvalidOperationException("The explicit password-change requirement was not reported.");
            Require(await Read(restricted, token), UaStatusCodes.BadUserAccessDenied);
            var self = new UaUserManagementClient(restricted); var policy = await self.ReadPasswordPolicyAsync(token);
            if ((policy.Options & PasswordOptionsMask.SupportInitialPasswordChange) == 0) throw new InvalidOperationException("The server did not advertise its implemented password-change capability.");
            await self.ChangePasswordAsync(InitialPassword, NextPassword, token); Require(await Read(restricted, token), UaStatusCodes.BadUserAccessDenied);
            await using var reactivated = clientSecurity.CreateClient(new() { UserName = "production-user", PasswordUtf8 = changed }); await Open(reactivated, endpoint, token);
            if (reactivated.SessionActivationStatus != UaStatusCodes.Good) throw new InvalidOperationException("The changed user did not activate normally.");
            Require(await Read(reactivated, token), UaStatusCodes.Good);
            await users.ModifyUserAsync("production-user", false, null, false, default, true, "Updated observer", token);
            var account = (await users.ReadAsync(token)).Users.Single(item => item.UserName == "production-user");
            if (account.Description != "Updated observer" || (account.UserConfiguration & UserConfigurationMask.MustChangePassword) != 0)
                throw new InvalidOperationException("The user metadata and password-change configuration are inconsistent.");
            await users.RemoveUserAsync("production-user", token);
            if (managed.GetUsers().Any(item => item.UserName == "production-user")) throw new InvalidOperationException("The removed user remained in the account directory.");
            await admin.CloseSessionAsync(new() { DeleteSubscriptions = true }, token);
        }
        finally { CryptographicOperations.ZeroMemory(initial); CryptographicOperations.ZeroMemory(changed); }
        Console.WriteLine("PASS: four source-generated user methods, explicit optional password change, exact activation status, role restriction, metadata update and account revocation.");
    }

    /// <summary>连接与会话激活分别等待，业务断言不以TCP成功替代实际认证。</summary>
    private static async Task Open(UaClient client, string endpoint, CancellationToken token) { await client.ConnectAsync(endpoint, token); await client.OpenSessionAsync(token); }
    /// <summary>以准确逐项结果验证权限及业务值。</summary>
    private static async Task<UaDataValue> Read(UaClient client, CancellationToken token) => (await client.ReadAsync(new() {
        NodesToRead = new[] { new ReadValueId { NodeId = Signal, AttributeId = UaAttributeIds.Value } } }, token)).Results!.Single();
    /// <summary>拒绝不携带旧正文，正常读取必须返回准确数值。</summary>
    private static void Require(UaDataValue value, uint status)
    {
        if (value.StatusCode != status || status == UaStatusCodes.Good && value.Value?.GetInt32() != 42 || status != UaStatusCodes.Good && value.Value != null)
            throw new InvalidOperationException("The user-controlled signal returned an unexpected status or value.");
    }
}
