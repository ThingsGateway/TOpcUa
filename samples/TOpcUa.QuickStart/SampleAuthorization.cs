using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.QuickStart;

/// <summary>
/// 在真实加密用户名会话中展示动态角色、属性专属写权限、无副作用拒绝及撤权恢复。
/// </summary>
internal sealed class SampleAuthorization
{
    /// <summary>
    /// 自定义角色使用应用命名空间，不将任意数字冒充标准角色身份。
    /// </summary>
    private static readonly UaNodeId Reader = new("Role.Reader", 1), Administrator = new("Role.Administrator", 1),
        Signal = new("Authorization.Signal", 1);
    /// <summary>
    /// 角色快照由当前示例独占，回调只借用稳定内存，不在每次读取时分配数组。
    /// </summary>
    private static readonly UaNodeId[] GrantedRoles = { Reader, Administrator }, RestrictedRoles = { Administrator };
    /// <summary>
    /// 角色仅授予已由用户名验证器认证的指定账户。
    /// </summary>
    private readonly string _subject;
    /// <summary>
    /// 读取授权变化独立于已激活会话，不需要重连或重新发送密码。
    /// </summary>
    private int _readEnabled = 1;

    /// <summary>
    /// 固定本次演示账户，密码始终归凭据所有者管理。
    /// </summary>
    private SampleAuthorization(string subject) => _subject = subject;

    /// <summary>
    /// 只根据已认证主体和当前宿主状态解析角色，客户端请求不能自行声明角色。
    /// </summary>
    private ReadOnlyMemory<UaNodeId> ResolveRoles(UaAuthenticatedUser user)
        => user.TokenType != UserTokenType.UserName || user.Subject != _subject ? default
            : Volatile.Read(ref _readEnabled) != 0 ? GrantedRoles : RestrictedRoles;

    /// <summary>
    /// 运行完整TCP闭环，所有拒绝都核对状态及正文，随后读回精确业务值证明合法操作仍可恢复。
    /// </summary>
    internal static async Task RunAsync(string endpoint, SampleSecurity clientSecurity, SampleSecurity serverSecurity, CancellationToken cancellationToken)
    {
        using var identity = new SampleUserName();
        var authorization = new SampleAuthorization(identity.ClientIdentity.UserName);
        await using var server = serverSecurity.CreateServer(SampleUserName.Validate,
            authorization: new UaAuthorizationOptions { ResolveRoles = authorization.ResolveRoles });
        var node = new UaNode(Signal, NodeClass.Variable, new UaQualifiedName(1, "Signal"), new UaLocalizedText("Signal"),
            UaNodeIds.Int32, new UaDataValue(UaVariant.FromInt32(42)), writable: true, options: new UaNodeOptions
            {
                WriteMask = (uint)(AttributeWriteMask.Description | AttributeWriteMask.Historizing),
                UserWriteMask = (uint)(AttributeWriteMask.Description | AttributeWriteMask.Historizing),
                AccessRestrictions = AccessRestrictionType.EncryptionRequired | AccessRestrictionType.SessionRequired,
                RolePermissions = new[]
                {
                    new RolePermissionType { RoleId = Reader, Permissions = PermissionType.Browse | PermissionType.Read },
                    new RolePermissionType { RoleId = Administrator, Permissions = PermissionType.WriteAttribute | PermissionType.WriteHistorizing }
                }
            });
        server.AddressSpace.AddNode(node);
        await server.StartAsync(endpoint, cancellationToken);
        await using var client = clientSecurity.CreateClient(identity.ClientIdentity);
        await client.ConnectAsync(endpoint, cancellationToken);
        await client.OpenSessionAsync(cancellationToken);
        RequireValue(await Read(client, UaAttributeIds.Value, cancellationToken), 42);
        var write = await client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[]
        {
            new WriteValue { NodeId = Signal, AttributeId = UaAttributeIds.Value, Value = new UaDataValue(UaVariant.FromInt32(99)) },
            new WriteValue { NodeId = Signal, AttributeId = UaAttributeIds.Description,
                Value = new UaDataValue(new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText("Authorized signal"))) },
            new WriteValue { NodeId = Signal, AttributeId = UaAttributeIds.Historizing, Value = new UaDataValue(UaVariant.FromBoolean(true)) }
        }
        }, cancellationToken);
        if (!write.Results!.SequenceEqual(new[] { UaStatusCodes.BadUserAccessDenied, UaStatusCodes.Good, UaStatusCodes.Good }))
            throw new InvalidOperationException("Attribute writes did not enforce the distinct permission contracts.");
        RequireValue(await Read(client, UaAttributeIds.Value, cancellationToken), 42);
        var description = await Read(client, UaAttributeIds.Description, cancellationToken);
        var historizing = await Read(client, UaAttributeIds.Historizing, cancellationToken);
        if (description.StatusCode != UaStatusCodes.Good || description.Value?.Value is not UaLocalizedText { Text: "Authorized signal" }
            || historizing.StatusCode != UaStatusCodes.Good || historizing.Value?.GetBoolean() != true)
            throw new InvalidOperationException("The authorized metadata writes were not visible in the current session.");
        Volatile.Write(ref authorization._readEnabled, 0);
        var denied = await Read(client, UaAttributeIds.Value, cancellationToken);
        if (denied.StatusCode != UaStatusCodes.BadUserAccessDenied || denied.Value != null)
            throw new InvalidOperationException("The revoked session returned a protected value.");
        Volatile.Write(ref authorization._readEnabled, 1);
        RequireValue(await Read(client, UaAttributeIds.Value, cancellationToken), 42);
        Console.WriteLine("PASS: authenticated roles, distinct attribute permissions, denied write without side effects, revocation and recovery.");
    }

    /// <summary>
    /// 同一正式Read服务用于当前值和元数据，所有响应都经过源生成编解码。
    /// </summary>
    private static async Task<UaDataValue> Read(UaClient client, uint attribute, CancellationToken cancellationToken)
        => (await client.ReadAsync(new ReadRequest
        {
            NodesToRead = new[]
            { new ReadValueId { NodeId = Signal, AttributeId = attribute } }
        }, cancellationToken)).Results!.Single();

    /// <summary>
    /// 读取成功还必须核对精确数值，空成功或错误正文都不能作为演示通过。
    /// </summary>
    private static void RequireValue(UaDataValue value, int expected)
    {
        if (value.StatusCode != UaStatusCodes.Good || value.Value?.Type != UaBuiltInType.Int32 || value.Value?.GetInt32() != expected)
            throw new InvalidOperationException("The authorized read did not return the expected Int32 value.");
    }
}
