using System;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.QuickStart;

/// <summary>真实加密TCP同时承载访问令牌与普通Session，展示源生成服务、权限及通道续期。</summary>
internal static class SampleTcpSessionless
{
    /// <summary>令牌仅授权本例主体，不能由应用URI或请求字段替代。</summary>
    private const string Subject = "sample-operator";
    /// <summary>示例的业务变量独立于标准命名空间。</summary>
    private static readonly UaNodeId ValueId = new("SessionlessSample.Value", 1);
    /// <summary>仅普通Session可读的变量用于展示SessionRequired约束。</summary>
    private static readonly UaNodeId SessionValueId = new("SessionlessSample.SessionValue", 1);

    /// <summary>本机例子生成一次性凭据、不持久保存；部署应替换为自己的令牌签发与校验后端。</summary>
    internal static async Task RunAsync(string endpoint, SampleSecurity clientSecurity, SampleSecurity serverSecurity, CancellationToken cancellationToken)
    {
        var credential = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)); var expires = DateTimeOffset.UtcNow.AddMinutes(1);
        await using var server = serverSecurity.CreateServer(sessionless: new()
        {
            MaximumPendingRequests = 16,
            MaximumPendingRequestsPerChannel = 4,
            ValidateAccessToken = (value, token) =>
            {
                token.ThrowIfCancellationRequested();
                return ValueTask.FromResult<UaSessionlessIdentity?>(string.Equals(value, credential, StringComparison.Ordinal)
                    ? new(UserTokenType.IssuedToken, Subject, expires) : null);
            }
        });
        server.AddressSpace.AddNode(new(ValueId, NodeClass.Variable, new(1, "Value"), new("Sessionless value"), UaNodeIds.Int32,
            new(UaVariant.FromInt32(41)), writable: true, options: new()
            {
                RolePermissions = new[] { new RolePermissionType {
                RoleId = UaNodeIds.WellKnownRoleAuthenticatedUser, Permissions = PermissionType.Read | PermissionType.Write } }
            }));
        server.AddressSpace.AddNode(new(SessionValueId, NodeClass.Variable, new(1, "SessionValue"), new("Session required"), UaNodeIds.Int32,
            new(UaVariant.FromInt32(9)), options: new() { AccessRestrictions = AccessRestrictionType.SessionRequired }));
        await server.StartAsync(endpoint, cancellationToken);
        await using var client = clientSecurity.CreateClient(); await client.ConnectAsync(endpoint, cancellationToken);
        var sessionless = client.CreateSessionlessTransport(new(credential));
        if (Value(await sessionless.ReadAsync(Read(ValueId), cancellationToken)) != 41 || !client.AuthenticationToken.IsNull)
            throw new InvalidOperationException("The sessionless read created a session or returned an unexpected value.");
        var write = await sessionless.WriteAsync(new()
        {
            NodesToWrite = new[] { new WriteValue { NodeId = ValueId, AttributeId = UaAttributeIds.Value,
            Value = new(UaVariant.FromInt32(42)) } }
        }, cancellationToken);
        if (write.Results is not { Length: 1 } || write.Results[0] != UaStatusCodes.Good)
            throw new InvalidOperationException("The sessionless write did not succeed.");
        await client.OpenSessionAsync(cancellationToken); var original = client.AuthenticationToken;
        if (Value(await client.ReadAsync(Read(SessionValueId), cancellationToken)) != 9
            || (await sessionless.ReadAsync(Read(SessionValueId), cancellationToken)).Results!.Single().StatusCode != UaStatusCodes.BadSessionIdInvalid)
            throw new InvalidOperationException("The sessionless request borrowed ordinary session privileges.");
        await client.RenewSecureChannelAsync(cancellationToken);
        if (Value(await sessionless.ReadAsync(Read(ValueId), cancellationToken)) != 42 || client.AuthenticationToken != original
            || Value(await client.ReadAsync(Read(SessionValueId), cancellationToken)) != 9)
            throw new InvalidOperationException("The sessionless transport did not preserve its channel and the coexisting session.");
        Console.WriteLine("PASS: encrypted TCP sessionless read/write, channel renewal and ordinary session isolation completed.");
    }

    /// <summary>正式服务请求只使用具名属性常量，不在本地读取服务器状态。</summary>
    private static ReadRequest Read(UaNodeId id) => new() { NodesToRead = new[] { new ReadValueId { NodeId = id, AttributeId = UaAttributeIds.Value } } };
    /// <summary>唯一Good标量才是成功；逐项失败或缺值立即结束示例。</summary>
    private static int Value(ReadResponse response)
    {
        var result = response.Results!.Single();
        if (response.ResponseHeader.ServiceResult != UaStatusCodes.Good || result.StatusCode != UaStatusCodes.Good)
            throw new InvalidOperationException("The sessionless sample read did not succeed.");
        return result.Value!.Value.GetInt32();
    }
}
