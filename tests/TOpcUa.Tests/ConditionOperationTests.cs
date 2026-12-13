using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>宿主运行控制审批必须服从正式方法验证，否决、取消和重入不能留下半个状态转换。</summary>
public sealed class ConditionOperationTests
{
    /// <summary>控制方法的两种正式调用身份都覆盖，显示名只使用安全的方法名和入口标签。</summary>
    private static IEnumerable<TestCaseData> Controls()
    {
        var methods = new[]
        {
            ("Silence", UaNodeIds.AlarmConditionTypeSilence),
            ("Suppress", UaNodeIds.AlarmConditionTypeSuppress), ("Suppress2", UaNodeIds.AlarmConditionTypeSuppress2),
            ("Unsuppress", UaNodeIds.AlarmConditionTypeUnsuppress), ("Unsuppress2", UaNodeIds.AlarmConditionTypeUnsuppress2),
            ("RemoveFromService", UaNodeIds.AlarmConditionTypeRemoveFromService), ("RemoveFromService2", UaNodeIds.AlarmConditionTypeRemoveFromService2),
            ("PlaceInService", UaNodeIds.AlarmConditionTypePlaceInService), ("PlaceInService2", UaNodeIds.AlarmConditionTypePlaceInService2),
            ("Reset", UaNodeIds.AlarmConditionTypeReset), ("Reset2", UaNodeIds.AlarmConditionTypeReset2),
            ("TimedShelve", UaNodeIds.ShelvedStateMachineTypeTimedShelve), ("TimedShelve2", UaNodeIds.ShelvedStateMachineTypeTimedShelve2),
            ("OneShotShelve", UaNodeIds.ShelvedStateMachineTypeOneShotShelve), ("OneShotShelve2", UaNodeIds.ShelvedStateMachineTypeOneShotShelve2),
            ("Unshelve", UaNodeIds.ShelvedStateMachineTypeUnshelve), ("Unshelve2", UaNodeIds.ShelvedStateMachineTypeUnshelve2)
        };
        foreach (var method in methods)
            foreach (var instance in new[] { false, true })
                yield return new TestCaseData(method.Item1, method.Item2, instance).SetName("ConditionOperation_" + method.Item1 + (instance ? "_Instance" : "_Type"));
    }

    /// <summary>回调在已验证状态上批准或否决同一请求，否决不改EventId、注释或任何状态；后继批准才产生一次转换。</summary>
    [TestCaseSource(nameof(Controls))]
    public async Task EveryControlSupportsVetoBeforeMutationAndAValidRetry(string name, UaNodeId method, bool instance)
    {
        await using var server = new UaServer();
        var observing = false;
        var allowed = false;
        var calls = new List<UaConditionOperation>();
        var condition = server.Conditions.Create(new UaConditionOptions
        {
            NodeId = new("control-veto", 1),
            Name = "control-veto",
            Latching = true,
            OperationHandler = (operation, _) =>
            {
                if (!observing) return UaStatusCodes.Good;
                calls.Add(operation);
                Assert.That(operation.Condition.Current.EventId.ToArray(), Is.Not.Empty);
                return allowed ? UaStatusCodes.Good : UaStatusCodes.BadUserAccessDenied;
            }
        });
        var active = condition.SetActive(true);
        if (name.StartsWith("Unsuppress", StringComparison.Ordinal))
            Assert.That((await Call(server, condition.NodeId, UaNodeIds.AlarmConditionTypeSuppress)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        if (name.StartsWith("PlaceInService", StringComparison.Ordinal))
            Assert.That((await Call(server, condition.NodeId, UaNodeIds.AlarmConditionTypeRemoveFromService)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        if (name.StartsWith("Unshelve", StringComparison.Ordinal))
            Assert.That((await Call(server, condition.ShelvingStateId, UaNodeIds.ShelvedStateMachineTypeOneShotShelve)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        if (name.StartsWith("Reset", StringComparison.Ordinal))
        {
            condition.SetActive(false);
            Assert.That((await Call(server, condition.NodeId, UaNodeIds.AcknowledgeableConditionTypeAcknowledge,
                new[] { new UaVariant(UaBuiltInType.ByteString, active.EventId.ToArray()), new UaVariant(UaBuiltInType.LocalizedText, default(UaLocalizedText)) })).StatusCode,
                Is.EqualTo(UaStatusCodes.Good));
        }
        var target = name.Contains("Shelve", StringComparison.Ordinal) || name.StartsWith("Unshelve", StringComparison.Ordinal)
            ? condition.ShelvingStateId : condition.NodeId;
        var resolved = server.AddressSpace.Browse(new BrowseDescription
        {
            NodeId = target,
            BrowseDirection = BrowseDirection.Forward,
            ResultMask = UaBrowseResultMasks.All
        }).Single(item => item.BrowseName.Name == name).NodeId.NodeId;
        var requested = instance ? resolved : method;
        var inputs = name.StartsWith("TimedShelve", StringComparison.Ordinal) ? new[] { UaVariant.FromDouble(1000) } : Array.Empty<UaVariant>();
        if (name.EndsWith('2')) inputs = inputs.Append(new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText("host approval"))).ToArray();
        observing = true;
        var before = condition.Current;
        Assert.That((await Call(server, target, requested, inputs)).StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        AssertUnchanged(before, condition.Current);
        Assert.That(calls, Has.Count.EqualTo(1));
        Assert.That(calls[0].StandardMethodId, Is.EqualTo(method));
        Assert.That(calls[0].Request.ObjectId, Is.EqualTo(target));
        Assert.That(calls[0].Request.MethodId, Is.EqualTo(resolved));
        allowed = true;
        Assert.That((await Call(server, target, requested, inputs)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(calls, Has.Count.EqualTo(2));
        Assert.That(condition.Current.EventId.ToArray(), Is.Not.EqualTo(before.EventId.ToArray()));
        if (name.EndsWith('2')) Assert.That(condition.Current.Comment.Text, Is.EqualTo("host approval"));
    }

    /// <summary>错误参数、无效状态和预先取消在审批前拒绝，审批异常只影响当前操作，后继批准仍可执行。</summary>
    [Test]
    public async Task ValidationPrecedesApprovalAndAThrowingCallbackCannotPoisonLaterCalls()
    {
        await using var server = new UaServer();
        var count = 0;
        var throwing = true;
        var condition = server.Conditions.Create(new UaConditionOptions
        {
            NodeId = new("control-errors", 1),
            Name = "control-errors",
            OperationHandler = (_, _) => { count++; if (throwing) throw new InvalidOperationException("Injected host approval failure."); return UaStatusCodes.Good; }
        });
        var before = condition.Current;
        Assert.That((await Call(server, condition.NodeId, UaNodeIds.AlarmConditionTypeReset)).StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
        Assert.That((await Call(server, condition.ShelvingStateId, UaNodeIds.ShelvedStateMachineTypeTimedShelve, new[] { UaVariant.FromDouble(-1) })).StatusCode,
            Is.EqualTo(UaStatusCodes.BadShelvingTimeOutOfRange));
        Assert.That((await Call(server, condition.NodeId, UaNodeIds.AlarmConditionTypeSuppress2)).StatusCode, Is.EqualTo(UaStatusCodes.BadArgumentsMissing));
        Assert.That(count, Is.Zero);
        Assert.That((await Call(server, condition.NodeId, UaNodeIds.AlarmConditionTypeSuppress)).StatusCode, Is.EqualTo(UaStatusCodes.BadUnexpectedError));
        AssertUnchanged(before, condition.Current);
        throwing = false;
        Assert.That((await Call(server, condition.NodeId, UaNodeIds.AlarmConditionTypeSuppress)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(condition.Current.Suppressed, Is.True);
        Assert.That(count, Is.EqualTo(2));
    }

    /// <summary>回调内可读完整快照，但不能递归提交宿主输入；取消发生在审批期间也不能越过提交边界。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task ReentrantMutationAndCancellationCannotCommitAnApprovedStaleRequest(bool cancel)
    {
        await using var server = new UaServer();
        using var cancellation = new CancellationTokenSource();
        var first = true;
        var condition = server.Conditions.Create(new UaConditionOptions
        {
            NodeId = new("control-reentry", 1),
            Name = "control-reentry",
            OperationHandler = (operation, _) =>
            {
                if (first)
                {
                    first = false;
                    Assert.That(operation.Condition.Current.Active, Is.True);
                    Assert.That(Assert.Throws<UaException>(() => operation.Condition.SetActive(false))!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
                    if (cancel) cancellation.Cancel();
                }
                return UaStatusCodes.Good;
            }
        });
        condition.SetActive(true);
        var before = condition.Current;
        var request = new CallMethodRequest { ObjectId = condition.NodeId, MethodId = UaNodeIds.AlarmConditionTypeSuppress };
        if (cancel)
        {
            await Assert.ThatAsync(async () => await server.AddressSpace.CallAsync(request, cancellation.Token), Throws.InstanceOf<OperationCanceledException>());
            AssertUnchanged(before, condition.Current);
        }
        else Assert.That((await server.AddressSpace.CallAsync(request)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(condition.Current.Active, Is.True);
        Assert.That((await server.AddressSpace.CallAsync(request)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(condition.Current.Suppressed, Is.True);
    }

    /// <summary>审批中到期转换已提交时原请求必须重新拒绝，不能把旧搁置资格上的批准应用到新状态。</summary>
    [Test]
    public async Task ExpiryDuringApprovalInvalidatesThePendingTransition()
    {
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var advance = false;
        var condition = server.Conditions.Create(new UaConditionOptions
        {
            NodeId = new("control-expiry", 1),
            Name = "control-expiry",
            OperationHandler = (_, _) => { if (advance) { advance = false; clock.Advance(TimeSpan.FromSeconds(1)); } return UaStatusCodes.Good; }
        });
        Assert.That((await Call(server, condition.ShelvingStateId, UaNodeIds.ShelvedStateMachineTypeTimedShelve, new[] { UaVariant.FromDouble(1000) })).StatusCode,
            Is.EqualTo(UaStatusCodes.Good));
        advance = true;
        Assert.That((await Call(server, condition.NodeId, UaNodeIds.AlarmConditionTypeSuppress)).StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
        Assert.That(condition.Current.ShelvingState, Is.EqualTo(UaNodeIds.ShelvedStateMachineTypeUnshelved));
        Assert.That(condition.Current.Suppressed, Is.False);
        Assert.That((await Call(server, condition.NodeId, UaNodeIds.AlarmConditionTypeSuppress)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>审批中删除并重建相同身份后旧操作必须失效，不能将批准的注释或抑制状态写入替代实例。</summary>
    [Test]
    public async Task RemovalDuringApprovalCannotApplyTheOldRequestToAReplacementInstance()
    {
        await using var server = new UaServer();
        UaCondition? replacement = null;
        var condition = server.Conditions.Create(new UaConditionOptions
        {
            NodeId = new("control-replacement", 1),
            Name = "control-replacement",
            OperationHandler = (operation, _) =>
            {
                Assert.That(server.Conditions.Remove(operation.Condition.NodeId), Is.True);
                replacement = server.Conditions.Create(new UaConditionOptions { NodeId = operation.Condition.NodeId, Name = "replacement" });
                return UaStatusCodes.Good;
            }
        });
        Assert.That((await Call(server, condition.NodeId, UaNodeIds.AlarmConditionTypeSuppress2,
            new[] { new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText("stale approval")) })).StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        Assert.That(replacement, Is.Not.Null);
        Assert.That(replacement!.Current.Suppressed, Is.False);
        Assert.That(replacement.Current.Comment.Text, Is.Null);
        Assert.That((await Call(server, replacement.NodeId, UaNodeIds.AlarmConditionTypeSuppress)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(replacement.Current.Suppressed, Is.True);
    }

    /// <summary>预先取消和不可执行的方法不调用宿主审批，恢复正常执行资格后同一方法才能进入审批并成功。</summary>
    [Test]
    public async Task CancellationAndMethodPermissionsRejectBeforeCallingTheHost()
    {
        await using var server = new UaServer();
        var count = 0;
        var condition = server.Conditions.Create(new UaConditionOptions
        {
            NodeId = new("control-permissions", 1),
            Name = "control-permissions",
            OperationHandler = (_, _) => { count++; return UaStatusCodes.Good; }
        });
        var id = server.AddressSpace.Browse(new BrowseDescription
        {
            NodeId = condition.NodeId,
            BrowseDirection = BrowseDirection.Forward,
            ResultMask = UaBrowseResultMasks.All
        }).Single(item => item.BrowseName.Name == "Suppress").NodeId.NodeId;
        Assert.That(server.AddressSpace.TryGetNode(id, out var node), Is.True);
        var request = new CallMethodRequest { ObjectId = condition.NodeId, MethodId = id };
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThatAsync(async () => await server.AddressSpace.CallAsync(request, cancellation.Token), Throws.InstanceOf<OperationCanceledException>());
        Assert.That(count, Is.Zero);
        node!.Method!.Executable = false;
        Assert.That((await server.AddressSpace.CallAsync(request)).StatusCode, Is.EqualTo(UaStatusCodes.BadNotExecutable));
        node.Method.Executable = true;
        node.Method.UserExecutable = false;
        Assert.That((await server.AddressSpace.CallAsync(request)).StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(count, Is.Zero);
        Assert.That(condition.Current.Suppressed, Is.False);
        node.Method.UserExecutable = true;
        Assert.That((await server.AddressSpace.CallAsync(request)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(count, Is.EqualTo(1));
        Assert.That(condition.Current.Suppressed, Is.True);
    }

    /// <summary>真实TCP将标准否决状态交给源生成客户端，随后批准成功且只改变实际目标条件。</summary>
    [Test]
    public async Task HostVetoAndApprovalUseTheRealTcpMethodPipeline()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = new UaServer();
        var allowed = false;
        UaAuthenticatedUser? user = null;
        var condition = server.Conditions.Create(new UaConditionOptions
        {
            NodeId = new("tcp-veto", 1),
            Name = "tcp-veto",
            OperationHandler = (operation, _) => { user = operation.Request.User; return allowed ? UaStatusCodes.Good : UaStatusCodes.BadUserAccessDenied; }
        });
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var methods = new UaConditionClient(client);
        var before = condition.Current;
        var rejected = await Assert.ThrowsAsync<UaException>(async () => await methods.SuppressAsync(condition.NodeId, timeout.Token));
        Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        AssertUnchanged(before, condition.Current);
        Assert.That(user, Is.Not.Null);
        allowed = true;
        await methods.SuppressAsync(condition.NodeId, timeout.Token);
        Assert.That(condition.Current.Suppressed, Is.True);
    }

    /// <summary>所有断言都经过真实地址空间方法关系及参数验证，不直接执行条件处理器。</summary>
    private static ValueTask<CallMethodResult> Call(UaServer server, UaNodeId target, UaNodeId method, UaVariant[]? inputs = null)
        => server.AddressSpace.CallAsync(new CallMethodRequest { ObjectId = target, MethodId = method, InputArguments = inputs });

    /// <summary>快照每次独占复制EventId，按内容核对身份后比较其余全部字段及同一不可变事件正文。</summary>
    private static void AssertUnchanged(UaConditionSnapshot before, UaConditionSnapshot after)
    {
        Assert.That(after.EventId.ToArray(), Is.EqualTo(before.EventId.ToArray()));
        Assert.That(after with { EventId = before.EventId }, Is.EqualTo(before));
    }
}
