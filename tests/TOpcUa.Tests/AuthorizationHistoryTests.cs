using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>
/// 通过真实归档provider验证读取前、等待后及续点交付时的动态授权和游标释放。
/// </summary>
public sealed class AuthorizationHistoryTests
{
    /// <summary>
    /// 角色和会话使用独立字符串身份，历史节点沿用真实存储夹具的业务标识。
    /// </summary>
    private static readonly UaNodeId Role = new("history-role", 1), Session = new("history-authorization-session");

    /// <summary>
    /// 没有ReadHistory权限时不能进入provider，恢复角色后同一会话仍可取得完整合法数据。
    /// </summary>
    [Test]
    public async Task DeniedReadsDoNotOpenTheProviderAndRecoverAfterGrant()
    {
        using var store = new UaMemoryHistoryStore();
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert, HistoryStoreTests.Value(1, 10));
        var probe = new HistoryProviderProbe(store);
        await using var server = Server(probe);
        var allowed = false;
        var authorization = Context(server, () => allowed);
        using var history = new UaHistorySession(server, IdentityEncoding, authorization);
        var denied = (await history.ReadAsync(Read(), default)).Results![0];
        Assert.That(denied.StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(denied.HistoryData.EncodingId.IsNull, Is.True);
        Assert.That(probe.Opened, Is.Zero);
        allowed = true;
        var accepted = (await history.ReadAsync(Read(), default)).Results![0];
        Assert.That(Decode(accepted), Is.EqualTo(new[] { 10 }));
        Assert.That(probe.Opened, Is.EqualTo(1));
        Assert.That(probe.Released, Is.EqualTo(1));
    }

    /// <summary>
    /// 在provider真实取得游标后撤权或退休激活，迟到快照无正文返回且只释放一次，不占用后继名额。
    /// </summary>
    [TestCase(false, TestName = "AuthorizationHistory_RevokedDuringOpen")]
    [TestCase(true, TestName = "AuthorizationHistory_RetiredDuringOpen")]
    public async Task LateReadersAreRejectedAndReleasedAfterAuthorizationChanges(bool retire)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var store = new UaMemoryHistoryStore();
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert, HistoryStoreTests.Value(1, 10));
        var probe = new HistoryProviderProbe(store, pauseFirstOpen: true);
        await using var server = Server(probe);
        var allowed = true;
        var authorization = Context(server, () => Volatile.Read(ref allowed));
        using var history = new UaHistorySession(server, IdentityEncoding, authorization);
        var pending = history.ReadAsync(Read(), timeout.Token).AsTask();
        await probe.Entered.WaitAsync(timeout.Token);
        Assert.That(probe.Opened, Is.EqualTo(1));
        Assert.That(probe.Released, Is.Zero);
        if (retire) authorization.Retire();
        else Volatile.Write(ref allowed, false);
        probe.Resume();
        var denied = (await pending).Results![0];
        Assert.That(denied.StatusCode, Is.EqualTo(retire ? UaStatusCodes.BadSessionClosed : UaStatusCodes.BadUserAccessDenied));
        Assert.That(denied.HistoryData.EncodingId.IsNull, Is.True);
        Assert.That(denied.ContinuationPoint, Is.Null.Or.Empty);
        Assert.That(probe.Released, Is.EqualTo(1));
        Volatile.Write(ref allowed, true);
        using var next = new UaHistorySession(server, IdentityEncoding, Context(server, () => allowed));
        Assert.That(Decode((await next.ReadAsync(Read(), timeout.Token)).Results![0]), Is.EqualTo(new[] { 10 }));
        Assert.That(probe.Opened, Is.EqualTo(2));
        Assert.That(probe.Released, Is.EqualTo(2));
    }

    /// <summary>
    /// 真实页面已持有秘密正文后撤权或退休上下文，服务必须丢弃该页且释放快照；新会话仍能正常读取。
    /// </summary>
    [TestCase(false, TestName = "AuthorizationHistory_RevokedDuringPage")]
    [TestCase(true, TestName = "AuthorizationHistory_RetiredDuringPage")]
    public async Task LatePagesAreRejectedAndReleasedAfterAuthorizationChanges(bool retire)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var store = new UaMemoryHistoryStore();
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert, HistoryStoreTests.Value(1, 10));
        var probe = new HistoryProviderProbe(store, pauseFirstRead: true);
        await using var server = Server(probe);
        var allowed = true;
        var authorization = Context(server, () => Volatile.Read(ref allowed));
        using var history = new UaHistorySession(server, IdentityEncoding, authorization);
        var pending = history.ReadAsync(Read(), timeout.Token).AsTask();
        await probe.Entered.WaitAsync(timeout.Token);
        Assert.That(probe.Opened, Is.EqualTo(1));
        Assert.That(probe.Released, Is.Zero);
        if (retire) authorization.Retire();
        else Volatile.Write(ref allowed, false);
        probe.Resume();
        var denied = (await pending).Results![0];
        Assert.That(denied.StatusCode, Is.EqualTo(retire ? UaStatusCodes.BadSessionClosed : UaStatusCodes.BadUserAccessDenied));
        Assert.That(denied.HistoryData.EncodingId.IsNull, Is.True);
        Assert.That(denied.ContinuationPoint, Is.Null.Or.Empty);
        Assert.That(probe.Released, Is.EqualTo(1));
        Volatile.Write(ref allowed, true);
        using var next = new UaHistorySession(server, IdentityEncoding, Context(server, () => allowed));
        Assert.That(Decode((await next.ReadAsync(Read(), timeout.Token)).Results![0]), Is.EqualTo(new[] { 10 }));
        Assert.That(probe.Opened, Is.EqualTo(2));
        Assert.That(probe.Released, Is.EqualTo(2));
    }

    /// <summary>
    /// 续点也复查动态角色，被拒绝的旧游标立即回收，恢复后不能重放旧Token但能重新开读。
    /// </summary>
    [Test]
    public async Task RevokedContinuationIsConsumedAndReleasesItsSnapshot()
    {
        using var store = new UaMemoryHistoryStore();
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert, HistoryStoreTests.Value(1, 10), HistoryStoreTests.Value(2, 20));
        var probe = new HistoryProviderProbe(store);
        await using var server = Server(probe);
        var allowed = true;
        using var history = new UaHistorySession(server, IdentityEncoding, Context(server, () => allowed));
        var first = (await history.ReadAsync(Read(), default)).Results![0];
        Assert.That(Decode(first), Is.EqualTo(new[] { 10 }));
        Assert.That(first.ContinuationPoint, Has.Length.EqualTo(16));
        Assert.That(probe.Released, Is.Zero);
        allowed = false;
        var denied = (await history.ReadAsync(Read(first.ContinuationPoint), default)).Results![0];
        Assert.That(denied.StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(denied.HistoryData.EncodingId.IsNull, Is.True);
        Assert.That(probe.Released, Is.EqualTo(1));
        allowed = true;
        var stale = (await history.ReadAsync(Read(first.ContinuationPoint), default)).Results![0];
        Assert.That(stale.StatusCode, Is.EqualTo(UaStatusCodes.BadContinuationPointInvalid));
        Assert.That(Decode((await history.ReadAsync(Read(), default)).Results![0]), Is.EqualTo(new[] { 10 }));
        history.Dispose();
        Assert.That(probe.Opened, Is.EqualTo(2));
        Assert.That(probe.Released, Is.EqualTo(2));
    }

    /// <summary>
    /// Insert、Replace和Update分别要求插入、修改及两者，拒绝后读回原始归档证明没有隐藏副作用。
    /// </summary>
    [TestCase(PerformUpdateType.Insert, PermissionType.ModifyHistory)]
    [TestCase(PerformUpdateType.Replace, PermissionType.InsertHistory)]
    [TestCase(PerformUpdateType.Update, PermissionType.InsertHistory)]
    [TestCase(PerformUpdateType.Update, PermissionType.ModifyHistory)]
    public async Task UpdatePermissionsCannotBeSubstitutedForEachOther(PerformUpdateType operation, PermissionType granted)
    {
        using var store = new UaMemoryHistoryStore();
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert, HistoryStoreTests.Value(1, 10));
        await using var server = Server(store, PermissionType.ReadHistory | granted);
        using var history = new UaHistorySession(server, IdentityEncoding, Context(server, () => true));
        var update = new UpdateDataDetails
        {
            NodeId = HistoryStoreTests.NodeId,
            PerformInsertReplace = operation,
            UpdateValues = new[] { HistoryStoreTests.Value(operation == PerformUpdateType.Insert ? 2 : 1, 99) }
        };
        var result = (await history.UpdateAsync(new HistoryUpdateRequest
        { HistoryUpdateDetails = new[] { UaMessageEncoding.EncodeExtension(update) } }, "operator", default)).Results![0];
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        var unchanged = (await history.ReadAsync(Read(), default)).Results![0];
        Assert.That(Decode(unchanged), Is.EqualTo(new[] { 10 }));
        Assert.That(unchanged.ContinuationPoint, Is.Null.Or.Empty);
    }

    /// <summary>
    /// 插入和修改权限都不能代替删除，拒绝后保留原归档；重新授予删除权限后同一请求确实移除记录。
    /// </summary>
    [TestCase(false, TestName = "AuthorizationHistory_DeleteAtTime")]
    [TestCase(true, TestName = "AuthorizationHistory_DeleteRange")]
    public async Task DeletionRequiresItsOwnPermissionAndDoesNotMutateOnDenial(bool range)
    {
        using var store = new UaMemoryHistoryStore();
        await HistoryStoreTests.Update(store, PerformUpdateType.Insert, HistoryStoreTests.Value(1, 10));
        await using var server = Server(store, PermissionType.ReadHistory | PermissionType.InsertHistory | PermissionType.ModifyHistory);
        using var history = new UaHistorySession(server, IdentityEncoding, Context(server, () => true));
        HistoryUpdateDetails details = range
            ? new DeleteRawModifiedDetails
            {
                NodeId = HistoryStoreTests.NodeId,
                StartTime = HistoryStoreTests.Value(0, 0).SourceTimestamp!.Value,
                EndTime = HistoryStoreTests.Value(2, 0).SourceTimestamp!.Value
            }
            : new DeleteAtTimeDetails { NodeId = HistoryStoreTests.NodeId, ReqTimes = new[] { HistoryStoreTests.Value(1, 0).SourceTimestamp!.Value } };
        var request = new HistoryUpdateRequest { HistoryUpdateDetails = new[] { UaMessageEncoding.EncodeExtension(details) } };
        Assert.That((await history.UpdateAsync(request, "operator", default)).Results![0].StatusCode,
            Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(Decode((await history.ReadAsync(Read(), default)).Results![0]), Is.EqualTo(new[] { 10 }));
        Assert.That(server.AddressSpace.DeleteNode(new DeleteNodesItem { NodeId = HistoryStoreTests.NodeId, DeleteTargetReferences = true }),
            Is.EqualTo(UaStatusCodes.Good));
        server.AddressSpace.AddNode(new UaNode(HistoryStoreTests.NodeId, NodeClass.Variable, new UaQualifiedName(1, "HistoryValue"), default,
            UaNodeIds.Int32, options: new UaNodeOptions
            {
                AccessLevel = AccessLevelType.HistoryRead | AccessLevelType.HistoryWrite,
                RolePermissions = new[] { new RolePermissionType { RoleId = Role, Permissions = PermissionType.ReadHistory | PermissionType.DeleteHistory } }
            }));
        var deleted = (await history.UpdateAsync(request, "operator", default)).Results![0];
        Assert.That(deleted.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(deleted.OperationResults, range ? Is.Null : Is.EqualTo(new[] { UaStatusCodes.Good }));
        var empty = (await history.ReadAsync(Read(), default)).Results![0];
        Assert.That(empty.StatusCode, Is.EqualTo(UaStatusCodes.GoodNoData));
        Assert.That(((HistoryData)UaMessageEncoding.DecodeExtension(empty.HistoryData)!).DataValues, Is.Empty);
    }

    /// <summary>
    /// 注释属性本身获准仍不能绕过父变量历史权限，开读前和迟到快照都要拒绝且归还游标。
    /// </summary>
    [Test]
    public async Task AnnotationPropertiesRequireTheirParentPermissionsBeforeAndAfterProviderWaits()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var store = new UaMemoryHistoryStore();
        var sourceTime = HistoryStoreTests.Value(1, 0).SourceTimestamp!.Value;
        var annotation = new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, UaMessageEncoding.EncodeExtension(new Annotation
        { AnnotationTime = sourceTime.AddSeconds(1), Message = "private-note", UserName = "author" })), SourceTimestamp: sourceTime);
        Assert.That((await store.UpdateAnnotationsAsync(new UpdateStructureDataDetails
        {
            NodeId = HistoryStoreTests.NodeId,
            PerformInsertReplace = PerformUpdateType.Insert,
            UpdateValues = new[] { annotation }
        }, HistoryStoreTests.Context)).OperationResults,
            Is.EqualTo(new[] { UaStatusCodes.Good }));
        var probe = new AnnotationHistoryProbe(store) { PauseRead = true };
        await using var server = Server(probe, PermissionType.ReadHistory | PermissionType.InsertHistory);
        var propertyRole = new UaNodeId("annotation-property-role", 1);
        var propertyId = new UaNodeId("Annotations", 1);
        server.AddressSpace.AddNode(new UaNode(propertyId, NodeClass.Variable, new UaQualifiedName(0, "Annotations"), default,
            new UaNodeId(UaDataTypeIds.Annotation), options: new UaNodeOptions
            {
                AccessLevel = AccessLevelType.HistoryRead | AccessLevelType.HistoryWrite,
                RolePermissions = new[] { new RolePermissionType { RoleId = propertyRole,
                    Permissions = PermissionType.ReadHistory | PermissionType.InsertHistory } }
            }));
        server.AddressSpace.AddReference(HistoryStoreTests.NodeId, UaNodeIds.HasProperty, propertyId);
        var parentAllowed = false;
        var authorization = new UaAuthorizationContext(server.AddressSpace, new UaAuthorizationPolicy(new UaAuthorizationOptions
        { ResolveRoles = _ => Volatile.Read(ref parentAllowed) ? new[] { propertyRole, Role } : new[] { propertyRole } }),
            new UaAuthenticatedUser(UserTokenType.UserName, "operator", "urn:annotation-client", Session), MessageSecurityMode.SignAndEncrypt, TimeProvider.System);
        using var history = new UaHistorySession(server, IdentityEncoding, authorization);
        var request = Read();
        request.NodesToRead![0].NodeId = propertyId;
        var denied = (await history.ReadAsync(request, timeout.Token)).Results![0];
        Assert.That(denied.StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(denied.HistoryData.EncodingId.IsNull, Is.True);
        Assert.That(probe.Opened, Is.Zero);
        var update = new HistoryUpdateRequest
        {
            HistoryUpdateDetails = new[] { UaMessageEncoding.EncodeExtension(new UpdateStructureDataDetails
            { NodeId = propertyId, PerformInsertReplace = PerformUpdateType.Insert, UpdateValues = new[] { annotation } }) }
        };
        Assert.That((await history.UpdateAsync(update, "operator", timeout.Token)).Results![0].StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(probe.Updates, Is.Zero);
        Volatile.Write(ref parentAllowed, true);
        var pending = history.ReadAsync(request, timeout.Token).AsTask();
        await probe.ReadEntered.Task.WaitAsync(timeout.Token);
        Volatile.Write(ref parentAllowed, false);
        probe.ResumeRead.TrySetResult();
        denied = (await pending).Results![0];
        Assert.That(denied.StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(denied.HistoryData.EncodingId.IsNull, Is.True);
        Assert.That(probe.Released, Is.EqualTo(1));
        Volatile.Write(ref parentAllowed, true);
        var restored = (await history.ReadAsync(request, timeout.Token)).Results![0];
        Assert.That(restored.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var body = (HistoryData)UaMessageEncoding.DecodeExtension(restored.HistoryData)!;
        var actual = (Annotation)UaMessageEncoding.DecodeExtension((UaExtensionObject)body.DataValues!.Single().Value!.Value.Value!)!;
        Assert.That(actual.Message, Is.EqualTo("private-note"));
        Assert.That(actual.AnnotationTime, Is.EqualTo(sourceTime.AddSeconds(1)));
        Assert.That(probe.Opened, Is.EqualTo(2));
        Assert.That(probe.Released, Is.EqualTo(2));
    }

    /// <summary>
    /// 业务归档节点同时开放静态历史位和受测角色位，拒绝不能来自无关能力缺失。
    /// </summary>
    private static UaServer Server(IUaHistoryStore store, PermissionType permissions = PermissionType.ReadHistory)
    {
        var server = new UaServer { HistoryStore = store, HistoryOptions = new UaHistoryOptions { PageSize = 1, MaximumContinuationPoints = 1 } };
        server.AddressSpace.AddNode(new UaNode(HistoryStoreTests.NodeId, NodeClass.Variable, new UaQualifiedName(1, "HistoryValue"), default,
            UaNodeIds.Int32, HistoryStoreTests.Value(0, 0), options: new UaNodeOptions
            {
                AccessLevel = AccessLevelType.CurrentRead | AccessLevelType.HistoryRead | AccessLevelType.HistoryWrite,
                RolePermissions = new[] { new RolePermissionType { RoleId = Role, Permissions = permissions } }
            }));
        return server;
    }

    /// <summary>
    /// 动态角色闭包只用于宿主正常授权合同，读取器和游标仍使用完整生产路径。
    /// </summary>
    private static UaAuthorizationContext Context(UaServer server, Func<bool> allowed)
        => new(server.AddressSpace, new UaAuthorizationPolicy(new UaAuthorizationOptions
        {
            ResolveRoles = _ => allowed() ? new[] { Role } : Array.Empty<UaNodeId>()
        }), new UaAuthenticatedUser(UserTokenType.UserName, "operator", "urn:history-client", Session), MessageSecurityMode.SignAndEncrypt, TimeProvider.System);

    /// <summary>
    /// 一页读取的Token仍经真实HistoryReadValueId传入，不能直接访问内部快照。
    /// </summary>
    private static HistoryReadRequest Read(byte[]? token = null) => new()
    {
        HistoryReadDetails = UaMessageEncoding.EncodeExtension(HistoryStoreTests.Range(0, 4)),
        TimestampsToReturn = TimestampsToReturn.Both,
        NodesToRead = new[] { new HistoryReadValueId { NodeId = HistoryStoreTests.NodeId, ContinuationPoint = token } }
    };

    /// <summary>
    /// 解码前同时核对状态和正文身份，空错误响应不能充当空历史成功。
    /// </summary>
    private static int[] Decode(HistoryReadResult result)
    {
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(UaMessageEncoding.DecodeExtension(result.HistoryData), Is.TypeOf<HistoryData>());
        return ((HistoryData)UaMessageEncoding.DecodeExtension(result.HistoryData)!).DataValues!.Select(value => value.Value!.Value.GetInt32()).ToArray();
    }

    /// <summary>
    /// 用例不请求额外数据编码，授权之外的转换保持恒等且不伪造历史正文。
    /// </summary>
    private static UaDataValue IdentityEncoding(UaDataValue value, uint attribute, UaQualifiedName encoding) => value;
}
