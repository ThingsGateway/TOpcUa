using System;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>指定时刻总量、逐项错误和输出页长经过真实历史会话及TCP验证。</summary>
public sealed class AtTimeRequestBudgetTests
{
    /// <summary>每个节点和角色具有可读的稳定测试身份，不借用协议数值标识。</summary>
    private static readonly UaNodeId First = new("at-time-first", 1), Second = new("at-time-second", 1),
        Denied = new("at-time-denied", 1), Unknown = new("at-time-unknown", 1), Role = new("at-time-reader", 1),
        Session = new("at-time-session");

    /// <summary>固定历史原点使请求与归档的每个时刻精确对应。</summary>
    private static readonly DateTime Origin = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>有效项包含重复身份，未知及无权限节点不挤占其他节点预算并保留自己的错误。</summary>
    [TestCase("two-at-limit", 256, false, false)]
    [TestCase("two-over-limit", 257, false, true)]
    [TestCase("duplicate-at-limit", 256, true, false)]
    [TestCase("duplicate-over-limit", 257, true, true)]
    [TestCase("one-at-limit-with-invalid", 512, false, false)]
    [TestCase("one-over-limit-with-invalid", 513, false, true)]
    public async Task BudgetCountsValidItemsAndKeepsIndependentErrors(string scenario, int points, bool duplicate, bool exceeds)
    {
        using var store = await Store();
        var probe = new HistoryProviderProbe(store);
        await using var server = Server(probe, new UaHistoryOptions { MaximumAtTimeValuesPerRequest = 512, AtTimePageSize = 512 });
        using var history = new UaHistorySession(server, static (value, _, _) => value);
        var single = scenario.StartsWith("one-", StringComparison.Ordinal);
        var nodes = single ? new[] { Unknown, Denied, First } : new[] { Unknown, First, Denied, duplicate ? First : Second };
        var response = await history.ReadAsync(Request(points, nodes), default);
        Assert.That(response.Results, Has.Length.EqualTo(nodes.Length));
        for (var index = 0; index < nodes.Length; index++)
        {
            var result = response.Results![index];
            var status = nodes[index] == Unknown ? UaStatusCodes.BadNodeIdUnknown
                : nodes[index] == Denied ? UaStatusCodes.BadUserAccessDenied
                : exceeds ? UaStatusCodes.BadTooManyOperations : UaStatusCodes.Good;
            Assert.That(result.StatusCode, Is.EqualTo(status), scenario + " item " + index);
            if (status == UaStatusCodes.Good)
            {
                Assert.That(Values(result), Has.Length.EqualTo(points));
                Assert.That(result.ContinuationPoint, Is.Null.Or.Empty);
            }
            else
            {
                Assert.That(result.HistoryData.EncodingId.IsNull, Is.True);
                Assert.That(result.ContinuationPoint, Is.Null.Or.Empty);
            }
        }
        Assert.That(probe.Opened, Is.EqualTo(exceeds ? 0 : single ? 1 : 2));
        Assert.That(probe.Released, Is.EqualTo(probe.Opened));
    }

    /// <summary>显式预算将空时刻表按请求规模错误拒绝，缺省仍保留原有历史参数错误。</summary>
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task EmptyTimesRetainInvalidNodeErrors(bool enabled, bool nullTimes)
    {
        using var store = await Store();
        var probe = new HistoryProviderProbe(store);
        await using var server = Server(probe, new UaHistoryOptions { MaximumAtTimeValuesPerRequest = enabled ? 512 : 0 });
        using var history = new UaHistorySession(server, static (value, _, _) => value);
        var request = Request(0, [Unknown, Denied, First]);
        if (nullTimes) request.HistoryReadDetails = UaMessageEncoding.EncodeExtension(new ReadAtTimeDetails { ReqTimes = null });
        var results = (await history.ReadAsync(request, default)).Results!;
        Assert.That(results.Select(static value => value.StatusCode), Is.EqualTo(new[] { UaStatusCodes.BadNodeIdUnknown,
            UaStatusCodes.BadUserAccessDenied, enabled ? UaStatusCodes.BadTooManyOperations : UaStatusCodes.BadHistoryOperationInvalid }));
        Assert.That(probe.Opened, Is.Zero);
    }

    /// <summary>缺省总量仍按逐节点接受，缺省输出页继续受到普通页长与能力上限限制。</summary>
    [Test]
    public async Task DefaultOptionsKeepPerNodeAdmissionAndProviderLimit()
    {
        using var store = await Store();
        var provider = new DeclaredDataHistoryStore(store,
            new UaHistoryCapabilities { AccessHistoryData = true, MaxReturnDataValues = 7 });
        await using var server = Server(provider, new UaHistoryOptions { PageSize = 500, MaximumContinuationPoints = 2 });
        await StartAsync(server);
        using var history = new UaHistorySession(server, static (value, _, _) => value);
        var first = (await history.ReadAsync(Request(513, [First, Second]), default)).Results!;
        Assert.That(first.Select(static value => Values(value).Length), Is.EqualTo(new[] { 7, 7 }));
        Assert.That(first.All(static value => value.ContinuationPoint is { Length: > 0 }), Is.True);
        var release = new HistoryReadRequest
        {
            ReleaseContinuationPoints = true,
            TimestampsToReturn = TimestampsToReturn.Both,
            NodesToRead = [new() { NodeId = First, ContinuationPoint = first[0].ContinuationPoint },
                new() { NodeId = Second, ContinuationPoint = first[1].ContinuationPoint }]
        };
        Assert.That((await history.ReadAsync(release, default)).Results!.All(static value => value.StatusCode == UaStatusCodes.Good), Is.True);
        var reopened = (await history.ReadAsync(Request(7, [First, Second]), default)).Results!;
        Assert.That(reopened.Select(static value => Values(value).Length), Is.EqualTo(new[] { 7, 7 }));
        Assert.That(reopened.All(static value => value.ContinuationPoint is not { Length: > 0 }), Is.True);
    }

    /// <summary>独立页长覆盖普通页及数据能力值，原始历史仍按原页长分页。</summary>
    [Test]
    public async Task AtTimeOutputPageIsIndependentOfRawHistoryPage()
    {
        using var store = await Store();
        var provider = new DeclaredDataHistoryStore(store,
            new UaHistoryCapabilities { AccessHistoryData = true, MaxReturnDataValues = 500 });
        await using var server = Server(provider, new UaHistoryOptions
        { PageSize = 500, AtTimePageSize = 512, MaximumContinuationPoints = 1 });
        await StartAsync(server);
        using var history = new UaHistorySession(server, static (value, _, _) => value);
        var atTime = (await history.ReadAsync(Request(512, [First]), default)).Results![0];
        Assert.That(Values(atTime), Has.Length.EqualTo(512));
        Assert.That(atTime.ContinuationPoint, Is.Null.Or.Empty);
        var raw = (await history.ReadAsync(new HistoryReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Both,
            HistoryReadDetails = UaMessageEncoding.EncodeExtension(new ReadRawModifiedDetails { StartTime = Origin, EndTime = Origin.AddSeconds(599) }),
            NodesToRead = [new() { NodeId = First }]
        }, default)).Results![0];
        Assert.That(Values(raw), Has.Length.EqualTo(500));
        Assert.That(raw.ContinuationPoint, Is.Not.Empty);
        var release = new HistoryReadRequest
        {
            ReleaseContinuationPoints = true,
            TimestampsToReturn = TimestampsToReturn.Both,
            NodesToRead = [new() { NodeId = First, ContinuationPoint = raw.ContinuationPoint }]
        };
        Assert.That((await history.ReadAsync(release, default)).Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(Values((await history.ReadAsync(Request(512, [First]), default)).Results![0]), Has.Length.EqualTo(512));
    }

    /// <summary>被总量拒绝的继续请求不消费原令牌，释放不解析新时刻表且归还唯一游标。</summary>
    [Test]
    public async Task RejectedBatchKeepsContinuationAvailableForRetryAndRelease()
    {
        using var store = await Store();
        var probe = new HistoryProviderProbe(store);
        await using var server = Server(probe, new UaHistoryOptions
        { PageSize = 1, AtTimePageSize = 1, MaximumAtTimeValuesPerRequest = 2, MaximumContinuationPoints = 1 });
        using var history = new UaHistorySession(server, static (value, _, _) => value);
        var first = (await history.ReadAsync(Request(2, [First]), default)).Results![0];
        Assert.That(Values(first)[0].Value!.Value.GetInt32(), Is.Zero);
        var rejected = Request(2, [First, Second]);
        rejected.NodesToRead![0].ContinuationPoint = first.ContinuationPoint;
        Assert.That((await history.ReadAsync(rejected, default)).Results!.Select(static value => value.StatusCode),
            Is.All.EqualTo(UaStatusCodes.BadTooManyOperations));
        Assert.That(probe.Opened, Is.EqualTo(1));
        Assert.That(probe.Released, Is.Zero);
        var retry = Request(2, [First]);
        retry.NodesToRead![0].ContinuationPoint = first.ContinuationPoint;
        Assert.That(Values((await history.ReadAsync(retry, default)).Results![0])[0].Value!.Value.GetInt32(), Is.EqualTo(1));
        Assert.That(probe.Released, Is.EqualTo(1));
        var next = (await history.ReadAsync(Request(2, [First]), default)).Results![0];
        var release = new HistoryReadRequest
        {
            ReleaseContinuationPoints = true,
            TimestampsToReturn = TimestampsToReturn.Both,
            NodesToRead = [new() { NodeId = First, ContinuationPoint = next.ContinuationPoint }]
        };
        Assert.That((await history.ReadAsync(release, default)).Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var stale = Request(2, [First]);
        stale.NodesToRead![0].ContinuationPoint = next.ContinuationPoint;
        Assert.That((await history.ReadAsync(stale, default)).Results![0].StatusCode, Is.EqualTo(UaStatusCodes.BadContinuationPointInvalid));
        Assert.That(probe.Opened, Is.EqualTo(2));
        Assert.That(probe.Released, Is.EqualTo(2));
    }

    /// <summary>有效继续页的授权在预扫描被拒绝时仍须消费并释放游标，不能占住唯一名额。</summary>
    [Test]
    public async Task PrevalidatedDenialReleasesItsExistingContinuation()
    {
        using var store = await Store();
        var probe = new HistoryProviderProbe(store);
        await using var server = Server(probe, new UaHistoryOptions
        { AtTimePageSize = 1, MaximumAtTimeValuesPerRequest = 2, MaximumContinuationPoints = 1 }, true);
        var allowed = true;
        var authorization = Context(server, () => allowed ? [Role] : []);
        using var history = new UaHistorySession(server, static (value, _, _) => value, authorization);
        var first = (await history.ReadAsync(Request(2, [First]), default)).Results![0];
        Assert.That(first.ContinuationPoint, Is.Not.Empty);
        allowed = false;
        var denied = Request(2, [First, Unknown]);
        denied.NodesToRead![0].ContinuationPoint = first.ContinuationPoint;
        var response = await history.ReadAsync(denied, default);
        Assert.That(response.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(response.Results[1].StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        Assert.That(probe.Released, Is.EqualTo(1));
        allowed = true;
        var retry = Request(2, [First]);
        retry.NodesToRead![0].ContinuationPoint = first.ContinuationPoint;
        Assert.That((await history.ReadAsync(retry, default)).Results![0].StatusCode, Is.EqualTo(UaStatusCodes.BadContinuationPointInvalid));
        var next = (await history.ReadAsync(Request(2, [First]), default)).Results![0];
        Assert.That(next.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(next.ContinuationPoint, Is.Not.Empty);
        history.Dispose();
        Assert.That(probe.Released, Is.EqualTo(2));
    }

    /// <summary>预算预扫描后才撤权的继续项也释放快照，其他有效项仍保留总量错误。</summary>
    [Test]
    public async Task RevocationDuringBudgetRecheckReleasesItsContinuation()
    {
        using var store = await Store();
        var probe = new HistoryProviderProbe(store);
        await using var server = Server(probe, new UaHistoryOptions
        { AtTimePageSize = 1, MaximumAtTimeValuesPerRequest = 2, MaximumContinuationPoints = 1 }, true);
        var denyThird = false;
        var checks = 0;
        var authorization = Context(server, () => ++checks == 3 && denyThird ? [] : [Role]);
        using var history = new UaHistorySession(server, static (value, _, _) => value, authorization);
        var first = (await history.ReadAsync(Request(2, [First]), default)).Results![0];
        Assert.That(first.ContinuationPoint, Is.Not.Empty);
        checks = 0;
        denyThird = true;
        var over = Request(2, [First, Second]);
        over.NodesToRead![0].ContinuationPoint = first.ContinuationPoint;
        var failed = (await history.ReadAsync(over, default)).Results!;
        Assert.That(failed[0].StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(failed[1].StatusCode, Is.EqualTo(UaStatusCodes.BadTooManyOperations));
        Assert.That(probe.Released, Is.EqualTo(1));
        denyThird = false;
        var next = (await history.ReadAsync(Request(2, [First]), default)).Results![0];
        Assert.That(next.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(next.ContinuationPoint, Is.Not.Empty);
        history.Dispose();
        Assert.That(probe.Released, Is.EqualTo(2));
    }

    /// <summary>大时刻表与重复节点的乘积按宽整数计算，不因溢出错误放行。</summary>
    [Test]
    public async Task TotalCountDoesNotOverflowInt32()
    {
        using var store = await Store();
        var probe = new HistoryProviderProbe(store);
        await using var server = Server(probe, new UaHistoryOptions { MaximumAtTimeValuesPerRequest = int.MaxValue });
        using var history = new UaHistorySession(server, static (value, _, _) => value);
        var response = await history.ReadAsync(Request(50000, Enumerable.Repeat(First, 50000).ToArray()), default);
        Assert.That(response.Results, Has.Length.EqualTo(50000));
        Assert.That(response.Results!.All(static value => value.StatusCode == UaStatusCodes.BadTooManyOperations), Is.True);
        Assert.That(probe.Opened, Is.Zero);
    }

    /// <summary>超量预扫描仍响应真实授权回调触发的取消，不打开provider或转成逐项业务错误。</summary>
    [Test]
    public async Task CancellationDuringAdmissionStopsBeforeOpeningReaders()
    {
        using var store = await Store();
        var probe = new HistoryProviderProbe(store);
        using var cancellation = new CancellationTokenSource();
        await using var server = Server(probe, new UaHistoryOptions { MaximumAtTimeValuesPerRequest = 1 }, true);
        var checks = 0;
        var authorization = Context(server, () => { if (++checks == 2) cancellation.Cancel(); return [Role]; });
        using var history = new UaHistorySession(server, static (value, _, _) => value, authorization);
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await history.ReadAsync(Request(2, [First, Second]), cancellation.Token));
        Assert.That(checks, Is.EqualTo(2));
        Assert.That(probe.Opened, Is.Zero);
    }

    /// <summary>准入期间失去角色的节点保持独立拒绝，不使其他有效项超量或泄漏其历史值。</summary>
    [Test]
    public async Task RevokedNodeDoesNotConsumeAnotherNodesBudget()
    {
        using var store = await Store();
        var probe = new HistoryProviderProbe(store);
        await using var server = Server(probe, new UaHistoryOptions { MaximumAtTimeValuesPerRequest = 512, AtTimePageSize = 512 }, true);
        var checks = 0;
        var authorization = Context(server, () => ++checks == 2 ? [] : [Role]);
        using var history = new UaHistorySession(server, static (value, _, _) => value, authorization);
        var results = (await history.ReadAsync(Request(512, [First, Second]), default)).Results!;
        Assert.That(Values(results[0]), Has.Length.EqualTo(512));
        Assert.That(results[1].StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(results[1].HistoryData.EncodingId.IsNull, Is.True);
        Assert.That(probe.Opened, Is.EqualTo(1));
        Assert.That(probe.Released, Is.EqualTo(1));
    }

    /// <summary>总量准入不代替等待后的动态授权，失去角色或退役的会话仍释放迟到快照。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task AdmissionDoesNotBypassAuthorizationAfterProviderWait(bool retire)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var store = await Store();
        var probe = new HistoryProviderProbe(store, pauseFirstOpen: true);
        await using var server = Server(probe, new UaHistoryOptions
        { MaximumAtTimeValuesPerRequest = 512, AtTimePageSize = 512 }, true);
        var allowed = true;
        var authorization = Context(server, () => allowed ? [Role] : []);
        using var history = new UaHistorySession(server, static (value, _, _) => value, authorization);
        var pending = history.ReadAsync(Request(512, [Unknown, First]), timeout.Token).AsTask();
        await probe.Entered.WaitAsync(timeout.Token);
        if (retire) authorization.Retire();
        else allowed = false;
        probe.Resume();
        var response = await pending;
        Assert.That(response.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        Assert.That(response.Results[1].StatusCode, Is.EqualTo(retire ? UaStatusCodes.BadSessionClosed : UaStatusCodes.BadUserAccessDenied));
        Assert.That(response.Results[1].HistoryData.EncodingId.IsNull, Is.True);
        Assert.That(probe.Opened, Is.EqualTo(1));
        Assert.That(probe.Released, Is.EqualTo(1));
    }

    /// <summary>TCP入口交付相同逐项状态，超量之后的合法请求仍可一次返回完整512点。</summary>
    [Test]
    public async Task TcpBudgetFailureLeavesSessionHealthy()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var store = await Store();
        var probe = new HistoryProviderProbe(store);
        await using var server = Server(probe, new UaHistoryOptions { PageSize = 500, AtTimePageSize = 512, MaximumAtTimeValuesPerRequest = 512 });
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = "opc.tcp://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var failed = await client.HistoryReadAsync(Request(257, [First, Unknown, Denied, Second]), timeout.Token);
        Assert.That(failed.ResponseHeader!.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(failed.Results!.Select(static result => result.StatusCode), Is.EqualTo(new[]
        { UaStatusCodes.BadTooManyOperations, UaStatusCodes.BadNodeIdUnknown, UaStatusCodes.BadUserAccessDenied, UaStatusCodes.BadTooManyOperations }));
        var recovered = (await client.HistoryReadAsync(Request(512, [First]), timeout.Token)).Results![0];
        Assert.That(Values(recovered).Select(static value => value.Value!.Value.GetInt32()), Is.EqualTo(Enumerable.Range(0, 512)));
        Assert.That(recovered.ContinuationPoint, Is.Null.Or.Empty);
        Assert.That(probe.Opened, Is.EqualTo(1));
        Assert.That(probe.Released, Is.EqualTo(1));
    }

    /// <summary>超量请求的最后一次动态授权触发取消时，服务仍报告取消且不会打开数据源。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task CancellationDuringFinalBudgetRecheckStopsTheRequest(bool denyLast)
    {
        using var store = await Store();
        var probe = new HistoryProviderProbe(store);
        using var cancellation = new CancellationTokenSource();
        await using var server = Server(probe, new UaHistoryOptions { MaximumAtTimeValuesPerRequest = 1 }, true);
        var checks = 0;
        var authorization = Context(server, () =>
        {
            if (++checks != 4) return [Role];
            cancellation.Cancel();
            return denyLast ? [] : [Role];
        });
        using var history = new UaHistorySession(server, static (value, _, _) => value, authorization);
        var error = await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await history.ReadAsync(Request(2, [First, Second]), cancellation.Token));
        Assert.That(error!.CancellationToken, Is.EqualTo(cancellation.Token));
        Assert.That(checks, Is.EqualTo(4));
        Assert.That(probe.Opened, Is.Zero);
        Assert.That(probe.Released, Is.Zero);
    }

    /// <summary>当前公开配置拒绝负预算及无法安全分配的输出页；零仍是可用缺省语义。</summary>
    [TestCase(-1, 0)]
    [TestCase(10001, 0)]
    [TestCase(0, -1)]
    public void InvalidConfigurationFailsBeforeHistoryAdmission(int pageSize, int maximum)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new UaMemoryHistoryStore(new UaHistoryOptions
        { AtTimePageSize = pageSize, MaximumAtTimeValuesPerRequest = maximum }));
    }

    /// <summary>两个完整归档各有600条数据，能真实区分500条原始页与512个指定时刻。</summary>
    private static async Task<UaMemoryHistoryStore> Store()
    {
        var store = new UaMemoryHistoryStore();
        foreach (var node in new[] { First, Second })
        {
            var update = await store.UpdateAsync(new UpdateDataDetails
            {
                NodeId = node,
                PerformInsertReplace = PerformUpdateType.Insert,
                UpdateValues = Enumerable.Range(0, 600).Select(static index => new UaDataValue(UaVariant.FromInt32(index),
                    SourceTimestamp: Origin.AddSeconds(index), ServerTimestamp: Origin.AddSeconds(index))).ToArray()
            }, new("budget-fixture", Origin.AddDays(1)));
            Assert.That(update.OperationResults, Is.All.EqualTo(UaStatusCodes.Good));
        }
        return store;
    }

    /// <summary>有效节点提供历史权限，拒绝节点仅有实时读取位，避免用provider异常模拟授权结果。</summary>
    private static UaServer Server(IUaHistoryStore store, UaHistoryOptions options, bool requireRole = false)
    {
        var server = new UaServer { HistoryStore = store, HistoryOptions = options };
        foreach (var id in new[] { First, Second, Denied })
            server.AddressSpace.AddNode(new UaNode(id, NodeClass.Variable, new(1, id.StringIdentifier), default,
                UaNodeIds.Int32, new(UaVariant.FromInt32(0)), options: new UaNodeOptions
                {
                    AccessLevel = id == Denied ? AccessLevelType.CurrentRead : AccessLevelType.CurrentRead | AccessLevelType.HistoryRead,
                    RolePermissions = requireRole ? [new RolePermissionType { RoleId = Role, Permissions = PermissionType.ReadHistory }] : null
                }));
        return server;
    }

    /// <summary>为历史读取会话建立授权上下文，每次检查都从委托取得当时的角色。</summary>
    private static UaAuthorizationContext Context(UaServer server, Func<UaNodeId[]> roles)
        => new(server.AddressSpace, new UaAuthorizationPolicy(new UaAuthorizationOptions { ResolveRoles = _ => roles() }),
            new UaAuthenticatedUser(UserTokenType.UserName, "reader", "urn:at-time-client", Session),
            MessageSecurityMode.SignAndEncrypt, TimeProvider.System);

    /// <summary>通过真实启动捕获provider声明，监听资源随用例服务器一同释放。</summary>
    private static async Task StartAsync(UaServer server)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = "opc.tcp://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        await server.StartAsync(endpoint, timeout.Token);
    }

    /// <summary>每个节点项保留独立协议对象，重复节点不会意外共享可写的续点字段。</summary>
    private static HistoryReadRequest Request(int points, UaNodeId[] nodes) => new()
    {
        TimestampsToReturn = TimestampsToReturn.Both,
        HistoryReadDetails = UaMessageEncoding.EncodeExtension(new ReadAtTimeDetails
        { UseSimpleBounds = true, ReqTimes = Enumerable.Range(0, points).Select(static index => Origin.AddSeconds(index)).ToArray() }),
        NodesToRead = nodes.Select(static node => new HistoryReadValueId { NodeId = node }).ToArray()
    };

    /// <summary>先验证状态与具体正文身份，再比较真实值，错误空正文不能充当成功。</summary>
    private static UaHistoryValues Values(HistoryReadResult result)
    {
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var decoded = UaMessageEncoding.DecodeExtension(result.HistoryData);
        Assert.That(decoded, Is.TypeOf<HistoryData>());
        return ((HistoryData)decoded!).DataValues!;
    }
}
