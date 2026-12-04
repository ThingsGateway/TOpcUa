using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.QuickStart;

/// <summary>独立加密角色例子使用源生成客户端管理真实RoleSet，并在原会话上观察规则撤销与恢复。</summary>
internal static class SampleRoles
{
    /// <summary>业务变量由角色规则授予，稳定字符串身份与所有标准协议常量分开。</summary>
    private static readonly UaNodeId Signal = new("Roles.Signal", 1);

    /// <summary>显式证书由调用者拥有，用户名经过真实认证后才取得管理员；其余权限从RoleSet即时求值。</summary>
    internal static async Task RunAsync(string endpoint, SampleSecurity clientSecurity, SampleSecurity serverSecurity, CancellationToken token)
    {
        using var user = new SampleUserName(); await using var server = serverSecurity.CreateServer(SampleUserName.Validate);
        server.Roles.AddIdentity(UaRoleIds.SecurityAdmin, new() { CriteriaType = IdentityCriteriaType.UserName, Criteria = user.ClientIdentity.UserName });
        await server.StartAsync(endpoint, token);
        await using var client = clientSecurity.CreateClient(user.ClientIdentity); await client.ConnectAsync(endpoint, token); await client.OpenSessionAsync(token);
        var roles = new UaRoleClient(client); var role = await roles.AddRoleAsync("ProductionReader", server.ApplicationUri, token);
        var node = new UaNode(Signal, NodeClass.Variable, new(1, "Signal"), new("Signal"), UaNodeIds.Int32, new(UaVariant.FromInt32(42)),
            options: new() { RolePermissions = new[] { new RolePermissionType { RoleId = role, Permissions = PermissionType.Browse | PermissionType.Read } } });
        server.AddressSpace.AddNode(node); server.AddressSpace.AddReference(UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, Signal);
        var rule = new IdentityMappingRuleType { CriteriaType = IdentityCriteriaType.UserName, Criteria = user.ClientIdentity.UserName };
        await roles.AddIdentityAsync(role, rule, token); Require(await Read(client, token), UaStatusCodes.Good, 42);
        await roles.AddApplicationAsync(role, SampleSecurity.ClientApplicationUri, token); Require(await Read(client, token), UaStatusCodes.BadUserAccessDenied);
        await roles.SetApplicationsExcludeAsync(role, false, token); Require(await Read(client, token), UaStatusCodes.Good, 42);
        var endpointRule = new EndpointType { SecurityMode = MessageSecurityMode.SignAndEncrypt };
        await roles.AddEndpointAsync(role, endpointRule, token); Require(await Read(client, token), UaStatusCodes.BadUserAccessDenied);
        await roles.SetEndpointsExcludeAsync(role, false, token); Require(await Read(client, token), UaStatusCodes.Good, 42);
        var configuration = await roles.ReadAsync(role, token);
        if (configuration.Identities.Single().Criteria != rule.Criteria || configuration.Applications.Single() != SampleSecurity.ClientApplicationUri
            || configuration.Endpoints.Single().SecurityMode != MessageSecurityMode.SignAndEncrypt || configuration.ApplicationsExclude || configuration.EndpointsExclude)
            throw new InvalidOperationException("The role configuration did not preserve its exact typed fields.");
        await roles.RemoveEndpointAsync(role, endpointRule, token); await roles.RemoveApplicationAsync(role, SampleSecurity.ClientApplicationUri, token);
        await roles.RemoveIdentityAsync(role, rule, token); Require(await Read(client, token), UaStatusCodes.BadUserAccessDenied);
        node.UpdateValue(new(UaVariant.FromInt32(99))); await roles.AddIdentityAsync(role, rule, token); Require(await Read(client, token), UaStatusCodes.Good, 99);
        await roles.RemoveRoleAsync(role, token); Require(await Read(client, token), UaStatusCodes.BadUserAccessDenied);
        if (server.Roles.TryGet(role, out _) || server.AddressSpace.TryGetNode(role, out _)) throw new InvalidOperationException("The removed role remained in its directory or graph.");
        await client.CloseSessionAsync(new() { DeleteSubscriptions = true }, token);
        Console.WriteLine("PASS: eight source-generated role methods, exact structured configuration, application and endpoint flags, current-session revocation, recovery and removal.");
    }

    /// <summary>只读取目标逐项结果，服务头成功不能掩盖实际权限拒绝。</summary>
    private static async ValueTask<UaDataValue> Read(UaClient client, CancellationToken token)
        => (await client.ReadAsync(new() { NodesToRead = new[] { new ReadValueId { NodeId = Signal, AttributeId = UaAttributeIds.Value } } }, token)).Results!.Single();
    /// <summary>拒绝不得携带旧正文，恢复必须返回准确新值，不能仅用连接成功判定示例通过。</summary>
    private static void Require(UaDataValue value, uint status, int? expected = null)
    {
        if (value.StatusCode != status || expected is { } number && value.Value?.GetInt32() != number || expected == null && value.Value != null)
            throw new InvalidOperationException("The role-controlled read returned an unexpected status or value.");
    }
}
