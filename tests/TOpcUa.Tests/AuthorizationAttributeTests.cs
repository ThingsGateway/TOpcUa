using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 通过真实TCP验证角色、访问限制和归档属性的写权限、类型、掩码及原子拒绝。
/// </summary>
public sealed class AuthorizationAttributeTests
{
    /// <summary>
    /// 不同属性的专属权限分别授予独立角色，不能让通用属性写权限越权替代。
    /// </summary>
    private static readonly UaNodeId Reader = new("attribute-reader", 1), AttributeWriter = new("attribute-writer", 1),
        PermissionWriter = new("permission-writer", 1), HistorizingWriter = new("historizing-writer", 1),
        Signal = new("WritableAttributes", 1);
    /// <summary>
    /// 本夹具显式开放被测属性，默认节点仍没有元数据写权限。
    /// </summary>
    private const AttributeWriteMask Writable = AttributeWriteMask.RolePermissions | AttributeWriteMask.AccessRestrictions
        | AttributeWriteMask.Historizing | AttributeWriteMask.Description | AttributeWriteMask.WriteMask | AttributeWriteMask.UserWriteMask;
    /// <summary>
    /// 全部初始角色只属于当前用例，不共享宿主授权状态。
    /// </summary>
    private UaNodeId[] _roles = null!;
    /// <summary>
    /// 服务器及客户端拥有唯一真实连接，测试结束按相反顺序释放。
    /// </summary>
    private UaServer _server = null!;
    /// <summary>
    /// 业务状态的核对使用可信本地API，线上请求仍全部经过完整协议编解码。
    /// </summary>
    private UaNode _node = null!;
    /// <summary>
    /// 正常客户端用于服务级读回及逐项失败验证。
    /// </summary>
    private UaClient _client = null!;
    /// <summary>
    /// 所有网络等待共享用例自有取消源，超时能正常清理连接。
    /// </summary>
    private CancellationTokenSource _timeout = null!;

    /// <summary>
    /// 使用匿名真实激活和宿主授予的业务角色，安全通道限制的拒绝不会来自夹具认证失败。
    /// </summary>
    [SetUp]
    public async Task CreateState()
    {
        _timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        _roles = new[] { Reader, AttributeWriter, PermissionWriter, HistorizingWriter };
        _server = new UaServer { Authorization = new UaAuthorizationOptions { ResolveRoles = _ => Volatile.Read(ref _roles) } };
        _node = new UaNode(Signal, NodeClass.Variable, new UaQualifiedName(1, "WritableAttributes"), new UaLocalizedText("Signal"),
            UaNodeIds.Int32, new UaDataValue(UaVariant.FromInt32(42)), writable: true,
            options: new UaNodeOptions
            {
                WriteMask = (uint)Writable,
                UserWriteMask = (uint)Writable,
                RolePermissions = Grants()
            });
        _server.AddressSpace.AddNode(_node);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await _server.StartAsync(endpoint, _timeout.Token);
        _client = new UaClient();
        await _client.ConnectAsync(endpoint, _timeout.Token);
        await _client.OpenSessionAsync(_timeout.Token);
    }

    /// <summary>
    /// 连接和服务都由当前夹具拥有，不停止其它测试或用户运行实例。
    /// </summary>
    [TearDown]
    public async Task ReleaseState()
    {
        _timeout.Cancel();
        if (_client != null) await _client.DisposeAsync();
        if (_server != null) await _server.DisposeAsync();
        _timeout.Dispose();
    }

    /// <summary>
    /// 通用、角色和归档写权限分别验证，拒绝后原属性保留，恢复正确角色后同请求成功。
    /// </summary>
    [TestCase(UaAttributeIds.Description, TestName = "AuthorizationAttribute_DescriptionPermission")]
    [TestCase(UaAttributeIds.Historizing, TestName = "AuthorizationAttribute_HistorizingPermission")]
    [TestCase(UaAttributeIds.AccessRestrictions, TestName = "AuthorizationAttribute_RestrictionsPermission")]
    public async Task AttributeWritesRequireTheExactPermissionAndRecover(uint attribute)
    {
        var role = attribute == UaAttributeIds.Historizing ? HistorizingWriter : AttributeWriter;
        var before = _node.Read(attribute);
        Volatile.Write(ref _roles, new[] { Reader, attribute == UaAttributeIds.Historizing ? AttributeWriter : HistorizingWriter });
        var value = attribute == UaAttributeIds.Historizing ? UaVariant.FromBoolean(true)
            : attribute == UaAttributeIds.AccessRestrictions ? UaVariant.FromUInt16((ushort)AccessRestrictionType.SessionRequired)
            : new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText("Changed", "en"));
        Assert.That(await Write(attribute, value), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(_node.Read(attribute), Is.EqualTo(before));
        Volatile.Write(ref _roles, new[] { Reader, role });
        Assert.That(await Write(attribute, value), Is.EqualTo(UaStatusCodes.Good));
        var read = await Read(attribute);
        Assert.That(read.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(read.Value, Is.EqualTo(value));
    }

    /// <summary>
    /// 角色属性写入只接受WriteRolePermissions，发布后立即影响同一已激活会话的数据访问。
    /// </summary>
    [Test]
    public async Task RoleWritesAreCompiledAtomicallyAndApplyToTheCurrentSession()
    {
        var grants = Grants();
        grants[0].Permissions &= ~PermissionType.Read;
        var value = Encode(grants);
        Volatile.Write(ref _roles, new[] { Reader, AttributeWriter });
        Assert.That(await Write(UaAttributeIds.RolePermissions, value), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That((await Read(UaAttributeIds.Value)).Value!.Value.GetInt32(), Is.EqualTo(42));
        Volatile.Write(ref _roles, new[] { Reader, PermissionWriter });
        Assert.That(await Write(UaAttributeIds.RolePermissions, value), Is.EqualTo(UaStatusCodes.Good));
        var denied = await Read(UaAttributeIds.Value);
        Assert.That(denied.StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(denied.Value, Is.Null);
        var actual = (UaExtensionObject[])(await Read(UaAttributeIds.RolePermissions)).Value!.Value.Value!;
        Assert.That(actual.Select(item => ((RolePermissionType)UaMessageEncoding.DecodeExtension(item)!).Permissions),
            Is.EqualTo(grants.Select(item => item.Permissions)));
        Assert.That(await Write(UaAttributeIds.RolePermissions, Encode(Grants())), Is.EqualTo(UaStatusCodes.Good));
        Assert.That((await Read(UaAttributeIds.Value)).Value!.Value.GetInt32(), Is.EqualTo(42));
    }

    /// <summary>
    /// 非法条目与合法条目混合时整张表拒绝，不能先提交前缀导致已认证会话被部分撤权。
    /// </summary>
    [TestCase("wrong-model", UaStatusCodes.BadTypeMismatch)]
    [TestCase("null-role", UaStatusCodes.BadNodeAttributesInvalid)]
    [TestCase("reserved-permission", UaStatusCodes.BadNodeAttributesInvalid)]
    [TestCase("too-many", UaStatusCodes.BadEncodingLimitsExceeded)]
    public async Task InvalidRoleTablesLeaveTheOriginalPermissionsIntact(string partition, uint expected)
    {
        var revoked = UaMessageEncoding.EncodeExtension(new RolePermissionType { RoleId = Reader, Permissions = PermissionType.Browse });
        var invalid = partition == "wrong-model" ? UaMessageEncoding.EncodeExtension(new Argument { Name = "wrong" })
            : UaMessageEncoding.EncodeExtension(new RolePermissionType
            {
                RoleId = partition == "null-role" ? default : PermissionWriter,
                Permissions = partition == "reserved-permission" ? ~UaRolePermissions.All : PermissionType.Read
            });
        var items = partition == "too-many" ? Enumerable.Repeat(revoked, UaRolePermissions.MaximumRoles + 1).ToArray() : new[] { revoked, invalid };
        Assert.That(await Write(UaAttributeIds.RolePermissions, new UaVariant(UaBuiltInType.ExtensionObject, items, true)), Is.EqualTo(expected));
        Assert.That((await Read(UaAttributeIds.Value)).Value!.Value.GetInt32(), Is.EqualTo(42));
        var roles = (UaExtensionObject[])(await Read(UaAttributeIds.RolePermissions)).Value!.Value.Value!;
        Assert.That(roles.Select(item => ((RolePermissionType)UaMessageEncoding.DecodeExtension(item)!).Permissions),
            Is.EqualTo(Grants().Select(item => item.Permissions)));
    }

    /// <summary>
    /// 写入加密限制后立即阻止当前无加密会话的数值和后继元数据写入，旧通道不能清除自身限制。
    /// </summary>
    [Test]
    public async Task UpdatedSecurityRestrictionsProtectSubsequentOperations()
    {
        Assert.That(await Write(UaAttributeIds.AccessRestrictions, UaVariant.FromUInt16((ushort)AccessRestrictionType.EncryptionRequired)),
            Is.EqualTo(UaStatusCodes.Good));
        var denied = await Read(UaAttributeIds.Value);
        Assert.That(denied.StatusCode, Is.EqualTo(UaStatusCodes.BadSecurityModeInsufficient));
        Assert.That(denied.Value, Is.Null);
        Assert.That(await Write(UaAttributeIds.AccessRestrictions, UaVariant.FromUInt16(0)), Is.EqualTo(UaStatusCodes.BadSecurityModeInsufficient));
        Assert.That(_node.Read(UaAttributeIds.Value).Value!.Value.GetInt32(), Is.EqualTo(42));
        Assert.That(_node.AccessRestrictions, Is.EqualTo(AccessRestrictionType.EncryptionRequired));
    }

    /// <summary>
    /// 标准Null写入清除可选显式安全声明，不能错误保留旧限制或把缺失声明解释为无效数值。
    /// </summary>
    [Test]
    public async Task NullRestrictionsRestoreTheAbsentDeclaration()
    {
        Assert.That(await Write(UaAttributeIds.AccessRestrictions, UaVariant.FromUInt16((ushort)AccessRestrictionType.SessionRequired)),
            Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await Write(UaAttributeIds.AccessRestrictions, new UaVariant(UaBuiltInType.Null, null)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(_node.AccessRestrictions, Is.Null);
        Assert.That((await Read(UaAttributeIds.AccessRestrictions)).StatusCode, Is.EqualTo(UaStatusCodes.BadAttributeIdInvalid));
        Assert.That((await Read(UaAttributeIds.Value)).Value!.Value.GetInt32(), Is.EqualTo(42));
    }

    /// <summary>
    /// 服务器掩码与静态用户掩码分别决定拒绝状态，恢复它们后合法属性写入确实生效。
    /// </summary>
    [Test]
    public async Task StaticWriteMasksCannotBeBypassedByDynamicRoles()
    {
        var limited = (uint)(Writable & ~AttributeWriteMask.Historizing);
        Assert.That(await Write(UaAttributeIds.UserWriteMask, UaVariant.FromUInt32(limited)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await Write(UaAttributeIds.Historizing, UaVariant.FromBoolean(true)), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(_node.Read(UaAttributeIds.Historizing).Value!.Value.GetBoolean(), Is.False);
        Assert.That(await Write(UaAttributeIds.UserWriteMask, UaVariant.FromUInt32((uint)Writable)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await Write(UaAttributeIds.WriteMask, UaVariant.FromUInt32(limited)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await Write(UaAttributeIds.Historizing, UaVariant.FromBoolean(true)), Is.EqualTo(UaStatusCodes.BadNotWritable));
        Assert.That(_node.Read(UaAttributeIds.Historizing).Value!.Value.GetBoolean(), Is.False);
        Assert.That(await Write(UaAttributeIds.WriteMask, UaVariant.FromUInt32((uint)Writable)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(await Write(UaAttributeIds.Historizing, UaVariant.FromBoolean(true)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That((await Read(UaAttributeIds.Historizing)).Value!.Value.GetBoolean(), Is.True);
    }

    /// <summary>
    /// 不合法形状、范围、质量和时标都在提交前拒绝，真实后继合法写入证明会话仍可用。
    /// </summary>
    [TestCase("type", UaStatusCodes.BadTypeMismatch)]
    [TestCase("array", UaStatusCodes.BadTypeMismatch)]
    [TestCase("range", UaStatusCodes.BadIndexRangeInvalid)]
    [TestCase("status", UaStatusCodes.BadWriteNotSupported)]
    [TestCase("timestamp", UaStatusCodes.BadWriteNotSupported)]
    [TestCase("picoseconds", UaStatusCodes.BadWriteNotSupported)]
    [TestCase("reserved-restriction", UaStatusCodes.BadNodeAttributesInvalid)]
    public async Task InvalidAttributeWritesHaveNoPartialSideEffects(string partition, uint expected)
    {
        var attribute = partition == "reserved-restriction" ? UaAttributeIds.AccessRestrictions : UaAttributeIds.Description;
        var before = _node.Read(attribute);
        var text = new UaLocalizedText("Changed");
        var variant = partition switch
        {
            "type" => UaVariant.FromInt32(9),
            "array" => new UaVariant(UaBuiltInType.LocalizedText, new[] { text }, true),
            "reserved-restriction" => UaVariant.FromUInt16((ushort)~(AccessRestrictionType.SigningRequired | AccessRestrictionType.EncryptionRequired
                | AccessRestrictionType.SessionRequired | AccessRestrictionType.ApplyRestrictionsToBrowse)),
            _ => new UaVariant(UaBuiltInType.LocalizedText, text)
        };
        var request = new WriteValue
        {
            NodeId = Signal,
            AttributeId = attribute,
            IndexRange = partition == "range" ? "0" : null,
            Value = new UaDataValue(variant, partition == "status" ? UaStatusCodes.BadUnexpectedError : UaStatusCodes.Good,
                SourceTimestamp: partition is "timestamp" or "picoseconds" ? DateTime.UtcNow : null,
                SourcePicoseconds: partition == "picoseconds" ? (ushort)1 : (ushort)0)
        };
        Assert.That((await _client.WriteAsync(new WriteRequest { NodesToWrite = new[] { request } }, _timeout.Token)).Results,
            Is.EqualTo(new[] { expected }));
        Assert.That(_node.Read(attribute), Is.EqualTo(before));
        Assert.That(await Write(UaAttributeIds.Description, new UaVariant(UaBuiltInType.LocalizedText, text)), Is.EqualTo(UaStatusCodes.Good));
        Assert.That((await Read(UaAttributeIds.Description)).Value!.Value.Value, Is.EqualTo(text));
    }

    /// <summary>
    /// 每次都构造独立角色模型，服务端必须拥有编译副本而非借用调用方的DTO。
    /// </summary>
    private static RolePermissionType[] Grants() => new[]
    {
        new RolePermissionType { RoleId = Reader, Permissions = PermissionType.Browse | PermissionType.Read | PermissionType.ReadRolePermissions },
        new RolePermissionType { RoleId = AttributeWriter, Permissions = PermissionType.WriteAttribute },
        new RolePermissionType { RoleId = PermissionWriter, Permissions = PermissionType.WriteRolePermissions },
        new RolePermissionType { RoleId = HistorizingWriter, Permissions = PermissionType.WriteHistorizing }
    };

    /// <summary>
    /// 角色正文使用标准源生成编码，每一条都是实际ExtensionObject，不能仅传任意CLR对象。
    /// </summary>
    private static UaVariant Encode(RolePermissionType[] grants) => new(UaBuiltInType.ExtensionObject,
        grants.Select(item => UaMessageEncoding.EncodeExtension(item)).ToArray(), true);

    /// <summary>
    /// 元数据写入没有附带质量和时间戳，失败状态来自被测属性本身。
    /// </summary>
    private async Task<uint> Write(uint attribute, UaVariant value)
        => (await _client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[]
            { new WriteValue { NodeId = Signal, AttributeId = attribute, Value = new UaDataValue(value) } }
        }, _timeout.Token)).Results!.Single();

    /// <summary>
    /// 属性读回仍通过真实会话授权和TCP正文，不能用本地属性代替线上可见性。
    /// </summary>
    private async Task<UaDataValue> Read(uint attribute)
        => (await _client.ReadAsync(new ReadRequest
        {
            NodesToRead = new[]
            { new ReadValueId { NodeId = Signal, AttributeId = attribute } }
        }, _timeout.Token)).Results!.Single();
}
