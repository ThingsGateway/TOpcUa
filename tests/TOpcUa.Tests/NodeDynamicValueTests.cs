using System;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>标准动态变量复用节点的访问、范围和生命周期边界，读取器不能绕过在途撤权或阻止节点退场。</summary>
public sealed class NodeDynamicValueTests
{
    /// <summary>应用角色与会话使用显式业务身份，不借用标准匿名角色的默认能力。</summary>
    private static readonly UaNodeId Reader = new("dynamic-reader", 1), Session = new("dynamic-read-session");
    /// <summary>本例允许通过真实属性写入撤销和恢复两层静态读取位。</summary>
    private const AttributeWriteMask AccessMask = AttributeWriteMask.AccessLevel | AttributeWriteMask.UserAccessLevel;

    /// <summary>拒绝或已删除的节点不能执行取值委托，非Value属性也不能提前触发取值副作用。</summary>
    [TestCase("access", UaStatusCodes.BadNotReadable)]
    [TestCase("user", UaStatusCodes.BadUserAccessDenied)]
    [TestCase("role", UaStatusCodes.BadUserAccessDenied)]
    [TestCase("deleted", UaStatusCodes.BadNodeIdUnknown)]
    public void DeniedReadsNeverInvokeTheDynamicReader(string partition, uint expected)
    {
        var space = new UaAddressSpace("urn:dynamic-denial");
        var calls = 0;
        var options = new UaNodeOptions
        {
            ValueReader = () => { calls++; return new UaDataValue(UaVariant.FromInt32(42)); },
            AccessLevel = partition == "access" ? AccessLevelType.CurrentWrite : AccessLevelType.CurrentRead,
            UserAccessLevel = partition == "user" ? default(AccessLevelType) : AccessLevelType.CurrentRead,
            RolePermissions = new[] { new RolePermissionType { RoleId = Reader, Permissions = PermissionType.Browse | PermissionType.Read } }
        };
        var node = Variable(space, options);
        var context = Context(space, () => partition == "role" ? Array.Empty<UaNodeId>() : new[] { Reader });
        Assert.That(node.Read(UaAttributeIds.BrowseName).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        if (partition == "deleted") Assert.That(space.DeleteNode(new DeleteNodesItem { NodeId = node.NodeId }), Is.EqualTo(UaStatusCodes.Good));
        var value = node.ReadAuthorized(UaAttributeIds.Value, context);
        Assert.That(value.StatusCode, Is.EqualTo(expected));
        Assert.That(value.Value, Is.Null);
        Assert.That(calls, Is.Zero);
    }

    /// <summary>取值期间撤销权限必须丢弃已计算正文，恢复后同节点和后继调用仍可正常读取。</summary>
    [TestCase("role", UaStatusCodes.BadUserAccessDenied)]
    [TestCase("access", UaStatusCodes.BadNotReadable)]
    [TestCase("user", UaStatusCodes.BadUserAccessDenied)]
    [TestCase("session", UaStatusCodes.BadSessionClosed)]
    public async Task InFlightReadsRecheckCurrentAccessBeforeReturningTheirPayload(string partition, uint expected)
    {
        var space = new UaAddressSpace("urn:dynamic-in-flight");
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var calls = 0;
        var roles = new[] { Reader };
        var node = Variable(space, new UaNodeOptions
        {
            WriteMask = (uint)AccessMask,
            UserWriteMask = (uint)AccessMask,
            RolePermissions = new[] { new RolePermissionType { RoleId = Reader, Permissions = PermissionType.Read } },
            ValueReader = () =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    entered.Set();
                    if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("The dynamic reader barrier was not released.");
                }
                return new UaDataValue(UaVariant.FromInt32(42));
            }
        });
        var context = Context(space, () => Volatile.Read(ref roles));
        var pending = Task.Run(() => node.ReadAuthorized(UaAttributeIds.Value, context));
        try
        {
            Assert.That(await Task.Run(() => entered.Wait(TimeSpan.FromSeconds(5))), Is.True);
            if (partition == "role") Volatile.Write(ref roles, Array.Empty<UaNodeId>());
            else if (partition == "session") context.Retire();
            else Assert.That(SetAccess(node, space, partition, false), Is.EqualTo(UaStatusCodes.Good));
        }
        finally { release.Set(); }
        var denied = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(denied.StatusCode, Is.EqualTo(expected));
        Assert.That(denied.Value, Is.Null);
        Volatile.Write(ref roles, new[] { Reader });
        if (partition == "session") context = Context(space, () => Volatile.Read(ref roles));
        if (partition is "access" or "user") Assert.That(SetAccess(node, space, partition, true), Is.EqualTo(UaStatusCodes.Good));
        var restored = node.ReadAuthorized(UaAttributeIds.Value, context);
        Assert.That(restored.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(restored.Value!.Value.GetInt32(), Is.EqualTo(42));
        Assert.That(calls, Is.EqualTo(2));
    }

    /// <summary>真实删除必须能在取值尚未返回时完成，证明委托没有占用节点值锁；迟到正文不可复活被删除实例。</summary>
    [Test]
    public async Task DeletionCompletesOutsideTheValueReaderAndDiscardsItsInFlightValue()
    {
        var space = new UaAddressSpace("urn:dynamic-deletion");
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var node = Variable(space, new UaNodeOptions
        {
            ValueReader = () =>
        {
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("The dynamic reader barrier was not released.");
            return new UaDataValue(UaVariant.FromInt32(42));
        }
        });
        var pending = Task.Run(() => node.Read(UaAttributeIds.Value));
        try
        {
            Assert.That(await Task.Run(() => entered.Wait(TimeSpan.FromSeconds(5))), Is.True);
            var deleted = await Task.Run(() => space.DeleteNode(new DeleteNodesItem { NodeId = node.NodeId })).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(deleted, Is.EqualTo(UaStatusCodes.Good));
        }
        finally { release.Set(); }
        var value = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(value.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        Assert.That(value.Value, Is.Null);
        Assert.That(space.TryGetNode(node.NodeId, out _), Is.False);
    }

    /// <summary>读取器的UA错误只影响相应操作，后继读取保持范围裁剪和调用方要求的来源及服务器时标。</summary>
    [Test]
    public async Task DynamicFailuresRangesAndTimestampSelectionsRemainPerOperationOverTcp()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var source = clock.GetUtcNow().UtcDateTime.AddMinutes(-1);
        var fail = true;
        var node = Variable(server.AddressSpace, new UaNodeOptions
        {
            ValueReader = () => fail
            ? throw new UaException(UaStatusCodes.BadOutOfRange, "The dynamic input is outside its range.")
            : new UaDataValue(new UaVariant(UaBuiltInType.Int32, new[] { 10, 20, 30, 40 }, true),
                SourceTimestamp: source, SourcePicoseconds: 100)
        }, rank: UaValueRanks.OneDimension);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var request = new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Both,
            NodesToRead = new[]
        {
            new ReadValueId { NodeId = node.NodeId, AttributeId = UaAttributeIds.Value, IndexRange = "1:2" },
            new ReadValueId { NodeId = node.NodeId, AttributeId = UaAttributeIds.BrowseName }
        }
        };
        var failed = (await client.ReadAsync(request, timeout.Token)).Results!;
        Assert.That(failed[0].StatusCode, Is.EqualTo(UaStatusCodes.BadOutOfRange));
        Assert.That(failed[0].Value, Is.Null);
        Assert.That(failed[1].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        fail = false;
        foreach (var timestamps in new[] { TimestampsToReturn.Both, TimestampsToReturn.Source, TimestampsToReturn.Server, TimestampsToReturn.Neither })
        {
            request.TimestampsToReturn = timestamps;
            var value = (await client.ReadAsync(request, timeout.Token)).Results![0];
            Assert.That(value.StatusCode, Is.EqualTo(UaStatusCodes.Good));
            Assert.That(value.Value!.Value.Value, Is.EqualTo(new[] { 20, 30 }));
            var includeSource = timestamps is TimestampsToReturn.Both or TimestampsToReturn.Source;
            Assert.That(value.SourceTimestamp, Is.EqualTo(includeSource ? source : (DateTime?)null));
            Assert.That(value.SourcePicoseconds, Is.EqualTo(includeSource ? 100 : 0));
            Assert.That(value.ServerTimestamp, Is.EqualTo(timestamps is TimestampsToReturn.Both or TimestampsToReturn.Server
                ? clock.GetUtcNow().UtcDateTime : (DateTime?)null));
        }
        request.NodesToRead![0].IndexRange = "9";
        Assert.That((await client.ReadAsync(request, timeout.Token)).Results![0].StatusCode, Is.EqualTo(UaStatusCodes.BadIndexRangeNoData));
        request.NodesToRead![0].IndexRange = "0";
        Assert.That((await client.ReadAsync(request, timeout.Token)).Results![0].Value!.Value.Value, Is.EqualTo(new[] { 10 }));
    }

    /// <summary>向地址空间添加使用给定值秩和读写选项的 Int32 变量。</summary>
    private static UaNode Variable(UaAddressSpace space, UaNodeOptions options, int rank = UaValueRanks.Scalar)
    {
        var node = new UaNode(new UaNodeId("dynamic-value", 1), NodeClass.Variable, new UaQualifiedName(1, "Dynamic"), new UaLocalizedText("Dynamic"),
            UaNodeIds.Int32, new UaDataValue(UaVariant.FromInt32(0)), valueRank: rank, options: options);
        space.AddNode(node);
        return node;
    }

    /// <summary>角色通过生产授权策略动态求值，在途测试不缓存开始时的角色数组。</summary>
    private static UaAuthorizationContext Context(UaAddressSpace space, Func<UaNodeId[]> roles)
        => new(space, new UaAuthorizationPolicy(new UaAuthorizationOptions { ResolveRoles = _ => roles() }),
            new UaAuthenticatedUser(UserTokenType.UserName, "operator", "urn:dynamic-client", Session), MessageSecurityMode.None, TimeProvider.System);

    /// <summary>撤销和恢复通过现有属性写入合同提交，不能直接更改节点元数据字段。</summary>
    private static uint SetAccess(UaNode node, UaAddressSpace space, string partition, bool readable)
        => node.WriteAttribute(new WriteValue
        {
            NodeId = node.NodeId,
            AttributeId = partition == "access" ? UaAttributeIds.AccessLevel : UaAttributeIds.UserAccessLevel,
            Value = new UaDataValue(UaVariant.FromByte(readable ? (byte)AccessLevelType.CurrentRead : (byte)0))
        }, DateTime.UtcNow, space, null);
}
