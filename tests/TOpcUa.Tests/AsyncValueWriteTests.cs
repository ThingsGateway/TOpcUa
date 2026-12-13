using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>通过真实TCP写入验证异步业务完成、原值保留、所有权及并发模型和授权边界。</summary>
public sealed class AsyncValueWriteTests
{
    /// <summary>普通及业务节点采用独立应用身份，权限角色也不借用标准数字。</summary>
    private static readonly UaNodeId Signal = new("async-write-signal", 1), Other = new("async-write-other", 1),
        Operator = new("async-write-operator", 1), Editor = new("async-write-editor", 1);
    /// <summary>委托等待和响应使用本例取消预算，测试退出时先释放业务等待。</summary>
    private CancellationTokenSource _timeout = null!;
    /// <summary>本例独占服务器、值及授权来源。</summary>
    private UaServer _server = null!;
    /// <summary>真实已激活客户端用于全部服务操作。</summary>
    private UaClient _client = null!;
    /// <summary>业务阶段明确接收一次输入，不用日志或网络总计判断时序。</summary>
    private TaskCompletionSource<UaValueWriteContext> _entered = null!;
    /// <summary>测试选择何时完成真实异步业务响应。</summary>
    private TaskCompletionSource<uint> _release = null!;
    /// <summary>确认服务端收到取消并退出回调。</summary>
    private TaskCompletionSource _canceled = null!;
    /// <summary>同一委托的调用次数可区分先验证和先执行业务。</summary>
    private int _calls;
    /// <summary>权限可在业务等待期间独立撤销，读权限仍存在。</summary>
    private UaNodeId[] _roles = null!;
    /// <summary>用例可在业务进入后注入异常或长期保留并修改自己的输入。</summary>
    private UaValueWriteHandler? _behavior;

    /// <summary>每例安装相同标量业务节点和不带回调的对照节点，保证真实连接已激活。</summary>
    [SetUp]
    public async Task StartAsync()
    {
        _timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _canceled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _roles = new[] { Operator, Editor };
        _calls = 0;
        _behavior = null;
        _server = new UaServer { Authorization = new UaAuthorizationOptions { ResolveRoles = _ => Volatile.Read(ref _roles) } };
        Install(Signal, UaNodeIds.Int32, new(UaVariant.FromInt32(10)), UaValueRanks.Scalar, WriteAsync);
        Install(Other, UaNodeIds.Int32, new(UaVariant.FromInt32(20)), UaValueRanks.Scalar);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await _server.StartAsync(endpoint, _timeout.Token);
        _client = new UaClient();
        await _client.ConnectAsync(endpoint, _timeout.Token);
        await _client.OpenSessionAsync(_timeout.Token);
    }

    /// <summary>无论断言在哪失败都先结束回调，再停止客户端和服务端。</summary>
    [TearDown]
    public async Task StopAsync()
    {
        _release.TrySetResult(UaStatusCodes.BadRequestCancelledByClient);
        if (_timeout != null) await _timeout.CancelAsync();
        if (_client != null) await _client.DisposeAsync();
        if (_server != null) await _server.DisposeAsync();
        _timeout?.Dispose();
    }

    /// <summary>业务未完成时不发布新值，同一连接的读取和其他节点写入仍能完成。</summary>
    [Test]
    public async Task NetworkWriteWaitsForBusinessWithoutBlockingOtherOperations()
    {
        var pending = _client.WriteAsync(Request(Signal, new(UaVariant.FromInt32(11))), _timeout.Token).AsTask();
        var context = await _entered.Task.WaitAsync(_timeout.Token);
        Assert.That(pending.IsCompleted, Is.False);
        Assert.That(context.NodeId, Is.EqualTo(Signal));
        Assert.That(context.Value.Value!.Value.GetInt32(), Is.EqualTo(11));
        Assert.That(context.User, Is.Not.Null);
        Assert.That(context.User!.Value.SessionToken, Is.EqualTo(_client.AuthenticationToken));
        Assert.That((await Read(Signal)).Value!.Value.GetInt32(), Is.EqualTo(10));
        Assert.That(await Write(Other, new(UaVariant.FromInt32(21))), Is.EqualTo(UaStatusCodes.Good));
        Assert.That((await Read(Other)).Value!.Value.GetInt32(), Is.EqualTo(21));
        Assert.That(_calls, Is.EqualTo(1));
        _release.SetResult(UaStatusCodes.Good);
        Assert.That((await pending).Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Assert.That((await Read(Signal)).Value!.Value.GetInt32(), Is.EqualTo(11));
    }

    /// <summary>业务拒绝保留原值且只影响当前元素，普通后继写仍提交。</summary>
    [TestCase(UaStatusCodes.BadUserAccessDenied)]
    [TestCase(UaStatusCodes.Uncertain)]
    public async Task RejectedBusinessResultIsPerItemAndPreservesTheValue(uint status)
    {
        _release.SetResult(status);
        var result = await _client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[] {
            Item(Signal, new(UaVariant.FromInt32(11))), Item(Other, new(UaVariant.FromInt32(21))) }
        }, _timeout.Token);
        Assert.That(result.Results, Is.EqualTo(new[] { status, UaStatusCodes.Good }));
        Assert.That((await Read(Signal)).Value!.Value.GetInt32(), Is.EqualTo(10));
        Assert.That((await Read(Other)).Value!.Value.GetInt32(), Is.EqualTo(21));
        Assert.That(_calls, Is.EqualTo(1));
    }

    /// <summary>业务异常转换为本项协议失败，不能中断后继元素或把缓存提前改写。</summary>
    [TestCase(true, UaStatusCodes.BadOutOfRange)]
    [TestCase(false, UaStatusCodes.BadUnexpectedError)]
    public async Task HandlerExceptionsRemainPerItem(bool protocolFailure, uint status)
    {
        _behavior = (_, _) => throw (protocolFailure ? new UaException(UaStatusCodes.BadOutOfRange, "The value was rejected.")
            : new InvalidOperationException("The business write failed."));
        var result = await _client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[] {
            Item(Signal, new(UaVariant.FromInt32(11))), Item(Other, new(UaVariant.FromInt32(21))) }
        }, _timeout.Token);
        Assert.That(result.Results, Is.EqualTo(new[] { status, UaStatusCodes.Good }));
        Assert.That((await Read(Signal)).Value!.Value.GetInt32(), Is.EqualTo(10));
        Assert.That((await Read(Other)).Value!.Value.GetInt32(), Is.EqualTo(21));
    }

    /// <summary>待完成的原节点被删除或同编号替换后，回调成功也不得写入旧实例或替代节点。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task RemovedOrReplacedNodeRejectsLateCompletion(bool replace)
    {
        Assert.That(_server.AddressSpace.TryGetNode(Signal, out var original), Is.True);
        var pending = _client.WriteAsync(Request(Signal, new(UaVariant.FromInt32(11))), _timeout.Token).AsTask();
        await _entered.Task.WaitAsync(_timeout.Token);
        _server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(removedNodes: new[] { Signal }));
        if (replace) Install(Signal, UaNodeIds.Int32, new(UaVariant.FromInt32(90)), UaValueRanks.Scalar);
        _release.SetResult(UaStatusCodes.Good);
        Assert.That((await pending).Results, Is.EqualTo(new[] { UaStatusCodes.BadNodeIdUnknown }));
        Assert.That(original!.Read(UaAttributeIds.Value).StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        if (replace) Assert.That((await Read(Signal)).Value!.Value.GetInt32(), Is.EqualTo(90));
        Assert.That(await Write(Other, new(UaVariant.FromInt32(21))), Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>同一节点的声明在等待期改变会使原业务快照失效，不能重放回调或按新声明提交。</summary>
    [Test]
    public async Task ChangedNodeDeclarationRejectsLateCompletion()
    {
        var pending = _client.WriteAsync(Request(Signal, new(UaVariant.FromInt32(11))), _timeout.Token).AsTask();
        await _entered.Task.WaitAsync(_timeout.Token);
        var changed = await _client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[] { new WriteValue {
            NodeId = Signal, AttributeId = UaAttributeIds.DataType,
            Value = new(new UaVariant(UaBuiltInType.NodeId, UaNodeIds.Number)) } }
        }, _timeout.Token);
        Assert.That(changed.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        _release.SetResult(UaStatusCodes.Good);
        Assert.That((await pending).Results, Is.EqualTo(new[] { UaStatusCodes.BadInvalidState }));
        Assert.That((await Read(Signal)).Value!.Value.GetInt32(), Is.EqualTo(10));
        Assert.That(_calls, Is.EqualTo(1));
    }

    /// <summary>无关节点的模型变更不撤销当前业务请求，提交资格只绑定原实例及其当前声明。</summary>
    [Test]
    public async Task UnrelatedModelChangeDoesNotRejectThePendingWrite()
    {
        var pending = _client.WriteAsync(Request(Signal, new(UaVariant.FromInt32(11))), _timeout.Token).AsTask();
        await _entered.Task.WaitAsync(_timeout.Token);
        _server.AddressSpace.AddNode(new UaNode(new("unrelated-async-owner", 1), NodeClass.Object, new(1, "Unrelated"), default));
        _release.SetResult(UaStatusCodes.Good);
        Assert.That((await pending).Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Assert.That((await Read(Signal)).Value!.Value.GetInt32(), Is.EqualTo(11));
        Assert.That(_calls, Is.EqualTo(1));
    }

    /// <summary>标准版本属性仍在成功提交时才推进模型代次并报告一次事件，业务拒绝保持原值及代次。</summary>
    [TestCase(UaStatusCodes.Good, true)]
    [TestCase(UaStatusCodes.BadOutOfRange, false)]
    public async Task NodeVersionBusinessWritePublishesOnlyAfterSuccess(uint status, bool commits)
    {
        var id = new UaNodeId("async-write-node-version", 1);
        var property = new UaNode(id, NodeClass.Variable, new(0, "NodeVersion"), default, UaNodeIds.String,
            new(new UaVariant(UaBuiltInType.String, "initial")), writable: true, typeDefinition: UaNodeIds.PropertyType,
            options: new UaNodeOptions { ValueWriterAsync = WriteAsync });
        _server.AddressSpace.AddNode(property);
        _server.AddressSpace.AddReference(Signal, UaNodeIds.HasProperty, id);
        var before = property.Read(UaAttributeIds.Value);
        var version = _server.AddressSpace.ModelVersion;
        var events = 0;
        _server.AddressSpace.ModelChanged += _ => Interlocked.Increment(ref events);
        var pending = _client.WriteAsync(Request(id, new(new UaVariant(UaBuiltInType.String, "confirmed"))), _timeout.Token).AsTask();
        await _entered.Task.WaitAsync(_timeout.Token);
        Assert.That(property.Read(UaAttributeIds.Value), Is.EqualTo(before));
        Assert.That(_server.AddressSpace.ModelVersion, Is.EqualTo(version));
        Assert.That(events, Is.Zero);
        _release.SetResult(status);
        Assert.That((await pending).Results, Is.EqualTo(new[] { status }));
        Assert.That(property.Read(UaAttributeIds.Value).Value!.Value.Value, Is.EqualTo(commits ? "confirmed" : before.Value!.Value.Value));
        Assert.That(_server.AddressSpace.ModelVersion, Is.EqualTo(version + (commits ? 1 : 0)));
        Assert.That(events, Is.EqualTo(commits ? 1 : 0));
    }

    /// <summary>动态角色撤销在业务结束时重新求交，原回调不能凭早期身份发布值。</summary>
    [Test]
    public async Task RevokedPermissionRejectsLateCompletion()
    {
        var pending = _client.WriteAsync(Request(Signal, new(UaVariant.FromInt32(11))), _timeout.Token).AsTask();
        await _entered.Task.WaitAsync(_timeout.Token);
        Volatile.Write(ref _roles, new[] { Editor });
        _release.SetResult(UaStatusCodes.Good);
        Assert.That((await pending).Results, Is.EqualTo(new[] { UaStatusCodes.BadUserAccessDenied }));
        Assert.That((await Read(Signal)).Value!.Value.GetInt32(), Is.EqualTo(10));
        Volatile.Write(ref _roles, new[] { Operator, Editor });
        Assert.That(await Write(Other, new(UaVariant.FromInt32(21))), Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>重新激活退休旧认证代次，迟到回调不能借用新上下文的授权提交原请求。</summary>
    [Test]
    public async Task RetiredIdentityRejectsLateCompletion()
    {
        var node = _server.AddressSpace.TryGetNode(Signal, out var target) ? target! : throw new InvalidOperationException();
        var user = new UaAuthenticatedUser(UserTokenType.Anonymous, "host", "urn:async-write", new UaNodeId("old-session"));
        var authorization = new UaAuthorizationContext(_server.AddressSpace,
            new UaAuthorizationPolicy(new UaAuthorizationOptions { ResolveRoles = _ => Volatile.Read(ref _roles) }), user,
            MessageSecurityMode.None, TimeProvider.System);
        var pending = _server.AddressSpace.WriteAttributeAsync(Item(Signal, new(UaVariant.FromInt32(11))),
            DateTime.UtcNow, authorization, _timeout.Token).AsTask();
        await _entered.Task.WaitAsync(_timeout.Token);
        authorization.Retire();
        _release.SetResult(UaStatusCodes.Good);
        Assert.That(await pending, Is.EqualTo(UaStatusCodes.BadSessionClosed));
        Assert.That(node.Read(UaAttributeIds.Value).Value!.Value.GetInt32(), Is.EqualTo(10));
    }

    /// <summary>回调忽略已取消令牌并返回成功仍会被最终提交检查拦截，不把正常返回等同于提交资格。</summary>
    [Test]
    public async Task IgnoredCancellationCannotCommitLateSuccess()
    {
        _behavior = async (_, _) => await _release.Task;
        using var operation = new CancellationTokenSource();
        var pending = _server.AddressSpace.WriteAttributeAsync(Item(Signal, new(UaVariant.FromInt32(11))),
            DateTime.UtcNow, null, operation.Token).AsTask();
        await _entered.Task.WaitAsync(_timeout.Token);
        operation.Cancel();
        _release.SetResult(UaStatusCodes.Good);
        Assert.That(Assert.CatchAsync<OperationCanceledException>(async () => await pending), Is.Not.Null);
        Assert.That((await Read(Signal)).Value!.Value.GetInt32(), Is.EqualTo(10));
    }

    /// <summary>取消传入已进入的业务委托，后续批次元素不会执行，健康通道仍接受正常请求。</summary>
    [Test]
    public async Task CallerCancellationReachesHandlerAndStopsFollowingItems()
    {
        using var operation = new CancellationTokenSource();
        var pending = _client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[] {
            Item(Signal, new(UaVariant.FromInt32(11))), Item(Other, new(UaVariant.FromInt32(21))) }
        }, operation.Token).AsTask();
        await _entered.Task.WaitAsync(_timeout.Token);
        operation.Cancel();
        Assert.That(Assert.CatchAsync<OperationCanceledException>(async () => await pending), Is.Not.Null);
        await _canceled.Task.WaitAsync(_timeout.Token);
        Assert.That((await Read(Signal)).Value!.Value.GetInt32(), Is.EqualTo(10));
        Assert.That((await Read(Other)).Value!.Value.GetInt32(), Is.EqualTo(20));
        Assert.That(await Write(Other, new(UaVariant.FromInt32(22))), Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>明确期限在服务端取消业务，即使客户端自身期限更长也不提交超时值。</summary>
    [Test]
    public async Task ServiceDeadlineCancelsHandlerAndPreservesStoredValue()
    {
        var request = Request(Signal, new(UaVariant.FromInt32(11)));
        request.RequestHeader = new RequestHeader { TimeoutHint = 1000 };
        var pending = _client.WriteAsync(request, _timeout.Token).AsTask();
        await _entered.Task.WaitAsync(_timeout.Token);
        var error = await Assert.CatchAsync<UaException>(async () => await pending);
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadRequestCancelledByClient));
        await _canceled.Task.WaitAsync(_timeout.Token);
        Assert.That((await Read(Signal)).Value!.Value.GetInt32(), Is.EqualTo(10));
        Assert.That(await Write(Other, new(UaVariant.FromInt32(22))), Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>停止服务器取消正在等待的业务并等待其退出，未完成的新值不会在停机后发布。</summary>
    [Test]
    public async Task ShutdownCancelsAndDrainsTheBusinessCallback()
    {
        Assert.That(_server.AddressSpace.TryGetNode(Signal, out var node), Is.True);
        var pending = _client.WriteAsync(Request(Signal, new(UaVariant.FromInt32(11))), _timeout.Token).AsTask();
        await _entered.Task.WaitAsync(_timeout.Token);
        await _server.DisposeAsync();
        await _canceled.Task.WaitAsync(_timeout.Token);
        Assert.That(Assert.CatchAsync<Exception>(async () => await pending), Is.Not.Null);
        Assert.That(node!.Read(UaAttributeIds.Value).Value!.Value.GetInt32(), Is.EqualTo(10));
    }

    /// <summary>业务拥有的数组可在返回后继续使用；节点提交和线上请求分别使用独占存储。</summary>
    [Test]
    public async Task CallbackOwnsItsPayloadWithoutMutatingRequestOrCommittedValue()
    {
        var id = new UaNodeId("async-write-array", 1);
        int[]? captured = null;
        Install(id, UaNodeIds.Int32, new(new UaVariant(UaBuiltInType.Int32, new[] { 1, 2 }, true)), UaValueRanks.OneDimension,
            (context, _) => { captured = (int[])context.Value.Value!.Value.Value!; captured[0] = 99; return ValueTask.FromResult(UaStatusCodes.Good); });
        var input = new[] { 3, 4 };
        Assert.That(await Write(id, new(new UaVariant(UaBuiltInType.Int32, input, true))), Is.EqualTo(UaStatusCodes.Good));
        input[1] = 88;
        captured![1] = 77;
        Assert.That((int[])(await Read(id)).Value!.Value.Value!, Is.EqualTo(new[] { 3, 4 }));
        Assert.That(input, Is.EqualTo(new[] { 3, 88 }));
    }

    /// <summary>无效类型在调用前拒绝，显式同步节点写入也不能绕过异步业务。</summary>
    [Test]
    public async Task InvalidValueAndSynchronousWriteCannotBypassTheHandler()
    {
        Assert.That(await Write(Signal, new(UaVariant.FromDouble(1.5))), Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(_server.AddressSpace.TryGetNode(Signal, out var node), Is.True);
        Assert.That(node!.Write(new(UaVariant.FromInt32(12)), DateTime.UtcNow), Is.EqualTo(UaStatusCodes.BadWriteNotSupported));
        Assert.That(_calls, Is.Zero);
        Assert.That((await Read(Signal)).Value!.Value.GetInt32(), Is.EqualTo(10));
    }

    /// <summary>普通无回调节点保持同步完成，数值写不因异步扩展而排队或生成业务任务。</summary>
    [Test]
    public void OrdinaryValueWriteRetainsItsSynchronousCompletion()
    {
        var pending = _server.AddressSpace.WriteAttributeAsync(Item(Other, new(UaVariant.FromInt32(25))),
            DateTime.UtcNow, null, default);
        Assert.That(pending.IsCompletedSuccessfully, Is.True);
        Assert.That(pending.Result, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(_server.AddressSpace.TryGetNode(Other, out var node), Is.True);
        Assert.That(node!.Read(UaAttributeIds.Value).Value!.Value.GetInt32(), Is.EqualTo(25));
    }

    /// <summary>异步业务收到真实品质和源时标，成功提交仍按原节点写规则添加服务器时标。</summary>
    [Test]
    public async Task BusinessReceivesAndCommitsRequestedStatusAndSourceTimestamp()
    {
        var id = new UaNodeId("async-write-timestamp", 1);
        var node = new UaNode(id, NodeClass.Variable, new(1, "Timestamp"), default, UaNodeIds.Int32,
            new(UaVariant.FromInt32(1)), writable: true, options: new UaNodeOptions
            {
                ValueWriterAsync = WriteAsync,
                AccessLevel = AccessLevelType.CurrentRead | AccessLevelType.CurrentWrite | AccessLevelType.StatusWrite | AccessLevelType.TimestampWrite
            });
        _server.AddressSpace.AddNode(node);
        var time = new DateTime(2026, 12, 9, 0, 0, 0, DateTimeKind.Utc);
        var value = new UaDataValue(UaVariant.FromInt32(2), UaStatusCodes.Uncertain, time, SourcePicoseconds: 25);
        var pending = _client.WriteAsync(Request(id, value), _timeout.Token).AsTask();
        var context = await _entered.Task.WaitAsync(_timeout.Token);
        Assert.That(context.Value, Is.EqualTo(value));
        _release.SetResult(UaStatusCodes.Good);
        Assert.That((await pending).Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        var stored = node.Read(UaAttributeIds.Value);
        Assert.That(stored.Value, Is.EqualTo(value.Value));
        Assert.That(stored.StatusCode, Is.EqualTo(UaStatusCodes.Uncertain));
        Assert.That(stored.SourceTimestamp, Is.EqualTo(time));
        Assert.That(stored.SourcePicoseconds, Is.EqualTo(25));
        Assert.That(stored.ServerTimestamp, Is.Not.Null);
    }

    /// <summary>仅变量接受公开异步委托，和内部业务处理器同时配置时明确拒绝歧义。</summary>
    [Test]
    public void InvalidHandlerDeclarationsAreRejectedBeforeInstallation()
    {
        Assert.Throws<ArgumentException>(() => new UaNode(new("async-object", 1), NodeClass.Object, default, default,
            options: new UaNodeOptions { ValueWriterAsync = WriteAsync }));
        Assert.Throws<ArgumentException>(() => new UaNode(new("async-variable-type", 1), NodeClass.VariableType, default, default,
            options: new UaNodeOptions { ValueWriterAsync = WriteAsync }));
        Assert.Throws<ArgumentException>(() => new UaNode(new("ambiguous-writer", 1), NodeClass.Variable, default, default,
            options: new UaNodeOptions { ValueWriterAsync = WriteAsync, ValueWriter = static _ => UaStatusCodes.Good }));
    }

    /// <summary>带信息位的成功状态原样返回，只有业务确认成功时才发布独立缓存值。</summary>
    [Test]
    public async Task SuccessfulStatusPreservesProtocolInformation()
    {
        _release.SetResult(UaStatusCodes.GoodClamped);
        Assert.That(await Write(Signal, new(UaVariant.FromInt32(11))), Is.EqualTo(UaStatusCodes.GoodClamped));
        Assert.That((await Read(Signal)).Value!.Value.GetInt32(), Is.EqualTo(11));
    }

    /// <summary>支持选区时业务看到准确替换值，提交合并等待期间其他选区的更新而不覆盖它。</summary>
    [Test]
    public async Task RangeWriteMergesTheLatestUnaffectedValues()
    {
        var id = new UaNodeId("async-write-range", 1);
        var node = Install(id, UaNodeIds.Int32, new(new UaVariant(UaBuiltInType.Int32, new[] { 1, 2, 3 }, true)),
            UaValueRanks.OneDimension, WriteAsync);
        var pending = _client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[] {
            Item(id, new(new UaVariant(UaBuiltInType.Int32, new[] { 7 }, true)), "1") }
        }, _timeout.Token).AsTask();
        var context = await _entered.Task.WaitAsync(_timeout.Token);
        Assert.That(context.IndexRange!.ToString(), Is.EqualTo("1"));
        Assert.That((int[])context.Value.Value!.Value.Value!, Is.EqualTo(new[] { 7 }));
        node.UpdateValue(new UaDataValue(new UaVariant(UaBuiltInType.Int32, new[] { 9, 2, 8 }, true)));
        _release.SetResult(UaStatusCodes.Good);
        Assert.That((await pending).Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Assert.That((int[])(await Read(id)).Value!.Value.Value!, Is.EqualTo(new[] { 9, 7, 8 }));
    }

    /// <summary>越界与替换元素数不匹配均在调用业务前拒绝，不让外部RPC接受无效选区。</summary>
    [TestCase("8", 1, UaStatusCodes.BadIndexRangeNoData)]
    [TestCase("0:1", 1, UaStatusCodes.BadIndexRangeDataMismatch)]
    public async Task InvalidRangesDoNotReachBusiness(string range, int count, uint status)
    {
        var id = new UaNodeId("async-write-invalid-range", 1);
        Install(id, UaNodeIds.Int32, new(new UaVariant(UaBuiltInType.Int32, new[] { 1, 2, 3 }, true)),
            UaValueRanks.OneDimension, WriteAsync);
        var result = await _client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[] {
            Item(id, new(new UaVariant(UaBuiltInType.Int32, new int[count], true)), range) }
        }, _timeout.Token);
        Assert.That(result.Results, Is.EqualTo(new[] { status }));
        Assert.That(_calls, Is.Zero);
        Assert.That((int[])(await Read(id)).Value!.Value.Value!, Is.EqualTo(new[] { 1, 2, 3 }));
    }

    /// <summary>明确进入业务后才允许测试安排完成或取消，每例一次计数不混入普通写入。</summary>
    private async ValueTask<uint> WriteAsync(UaValueWriteContext context, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _calls);
        _entered.TrySetResult(context);
        try
        {
            return _behavior != null ? await _behavior(context, cancellationToken)
                : await _release.Task.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _canceled.TrySetResult();
            throw;
        }
    }

    /// <summary>所有测试节点提供相同写入和声明权限，实际撤销由每例动态角色控制。</summary>
    private UaNode Install(UaNodeId id, UaNodeId dataType, UaDataValue value, int rank, UaValueWriteHandler? writer = null)
    {
        var node = new UaNode(id, NodeClass.Variable, new(1, id.StringIdentifier), default, dataType, value,
            writable: true, valueRank: rank, options: new UaNodeOptions
            {
                ValueWriterAsync = writer,
                WriteMask = (uint)AttributeWriteMask.DataType,
                UserWriteMask = (uint)AttributeWriteMask.DataType,
                RolePermissions = new[] { new RolePermissionType { RoleId = Operator, Permissions = PermissionType.Write | PermissionType.Browse },
                    new RolePermissionType { RoleId = Editor, Permissions = PermissionType.Read | PermissionType.WriteAttribute } }
            });
        _server.AddressSpace.AddNode(node);
        return node;
    }

    /// <summary>所有值请求使用真实服务并保留逐项状态。</summary>
    private async Task<uint> Write(UaNodeId id, UaDataValue value)
        => (await _client.WriteAsync(Request(id, value), _timeout.Token)).Results!.Single();

    /// <summary>真实Read请求检测服务缓存，不能用委托保存的副本伪造读回。</summary>
    private async Task<UaDataValue> Read(UaNodeId id)
        => (await _client.ReadAsync(new ReadRequest
        {
            NodesToRead = new[] { new ReadValueId {
            NodeId = id, AttributeId = UaAttributeIds.Value } }
        }, _timeout.Token)).Results!.Single();

    /// <summary>每个请求独占模型，不共享可变RequestHeader或结果数组。</summary>
    private static WriteRequest Request(UaNodeId id, UaDataValue value) => new() { NodesToWrite = new[] { Item(id, value) } };

    /// <summary>单元素携带准确属性和可选选区，协议编号来自生成常量。</summary>
    private static WriteValue Item(UaNodeId id, UaDataValue value, string? range = null)
        => new() { NodeId = id, AttributeId = UaAttributeIds.Value, Value = value, IndexRange = range };
}
