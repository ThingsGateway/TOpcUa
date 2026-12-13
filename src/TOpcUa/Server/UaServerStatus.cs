using System;
using System.Threading;

using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>标准服务器状态直接观察本实例的监听生命周期，动态读取不创建后台任务或隐藏订阅。</summary>
public sealed class UaServerStatus
{
    /// <summary>时间和产品信息始终来自所属服务器，不共享其他实例的运行状态。</summary>
    private readonly UaServer _server;
    /// <summary>启动时间与状态一次发布；启动失败、并发关闭及完整读取不会得到撕裂的生命周期。</summary>
    private UaServerStatusSnapshot _snapshot;
    /// <summary>宿主可调整运行时服务程度；关闭状态始终公布零而不暴露残留健康值。</summary>
    private int _serviceLevel = byte.MaxValue;

    /// <summary>初始化只安装源生成布局，未开始监听的服务器保持Shutdown。</summary>
    internal UaServerStatus(UaServer server)
    {
        _server = server;
        _snapshot = new(DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc), ServerState.Shutdown);
        var space = server.AddressSpace;
        space.AddNode(new UaNode(UaNodeIds.ServerStatus, NodeClass.Variable, new(0, "ServerStatus"), new("ServerStatus"),
            UaNodeIds.ServerStatusDataType, typeDefinition: UaNodeIds.ServerStatusType,
            options: new UaNodeOptions { ValueReader = ReadStatus }));
        space.AddReference(UaNodeIds.Server, UaNodeIds.HasComponent, UaNodeIds.ServerStatus);
        foreach (var field in UaServerStatusLayout.Fields)
        {
            var path = field.Path;
            space.AddNode(new UaNode(field.Id, NodeClass.Variable, new(0, field.Name), new(field.Name), field.DataType,
                typeDefinition: field.Type, options: new UaNodeOptions { ValueReader = () => ReadField(path) }));
            space.AddReference(field.Parent, UaNodeIds.HasComponent, field.Id);
        }
        space.AddNode(new UaNode(UaNodeIds.ServerServiceLevel, NodeClass.Variable, new(0, "ServiceLevel"), new("ServiceLevel"),
            UaNodeIds.Byte, typeDefinition: UaNodeIds.PropertyType,
            options: new UaNodeOptions { ValueReader = () => new(UaVariant.FromByte(ServiceLevel)) }));
        space.AddReference(UaNodeIds.Server, UaNodeIds.HasProperty, UaNodeIds.ServerServiceLevel);
    }

    /// <summary>应用产品信息为不可变配置，单字段投影直接借用其不可变成员。</summary>
    internal UaServerInformation Information => _server.Information;
    /// <summary>成功监听的UTC时刻；未启动时为UTC最小值，构造阶段不执行宿主时钟回调。</summary>
    public DateTime StartTime => Volatile.Read(ref _snapshot).StartTime;
    /// <summary>每次读取取得所属TimeProvider的当前UTC，不缓存或假设墙钟单调。</summary>
    public DateTime CurrentTime => _server.TimeProvider.GetUtcNow().UtcDateTime;
    /// <summary>监听成功才进入Running，延后恢复公告或关闭开始即进入Shutdown。</summary>
    public ServerState State => Volatile.Read(ref _snapshot).State;
    /// <summary>返回独占构建信息正文，不允许修改响应污染后继读取。</summary>
    public BuildInfo BuildInfo => Information.Capture();
    /// <summary>按所属实例单调时钟向上取整剩余宽限；未安排或已经停止时为零。</summary>
    public uint SecondsTillShutdown => RemainingSeconds(Volatile.Read(ref _snapshot));
    /// <summary>延后恢复公布凭据可能失效的原因，普通关闭保持标准空文本。</summary>
    public UaLocalizedText ShutdownReason => Volatile.Read(ref _snapshot).ShutdownReason;
    /// <summary>宿主可信入口设置运行时服务程度，标准变量保持只读；停止后始终为零。</summary>
    public byte ServiceLevel
    {
        get => State == ServerState.Running ? (byte)Volatile.Read(ref _serviceLevel) : (byte)0;
        set => Volatile.Write(ref _serviceLevel, value);
    }
    /// <summary>完整状态只固定一次生命周期快照，当前时间和构建信息为本次响应独占。</summary>
    public ServerStatusDataType Current
    {
        get
        {
            var snapshot = Volatile.Read(ref _snapshot);
            return new()
            {
                StartTime = snapshot.StartTime,
                CurrentTime = CurrentTime,
                State = snapshot.State,
                BuildInfo = BuildInfo,
                SecondsTillShutdown = RemainingSeconds(snapshot),
                ShutdownReason = snapshot.ShutdownReason
            };
        }
    }

    /// <summary>时间由调用者在生命周期锁外捕获，确认未停止后才原子发布成功监听的代次。</summary>
    internal void Started(DateTime startTime) => Volatile.Write(ref _snapshot, new(startTime, ServerState.Running));
    /// <summary>停止最先公布Shutdown，后继在途资源排空不继续对外宣称健康运行。</summary>
    internal void Stopped()
    {
        UaServerStatusSnapshot previous;
        do
        {
            previous = Volatile.Read(ref _snapshot);
        } while (!ReferenceEquals(Interlocked.CompareExchange(ref _snapshot,
            new(previous.StartTime, ServerState.Shutdown) { ShutdownReason = previous.ShutdownReason }, previous), previous));
    }

    /// <summary>完整响应已提交后才公布延后关机；返回原子状态身份供失败时有条件撤回。</summary>
    internal UaServerStatusSnapshot AnnounceReset(TimeSpan delay)
    {
        var started = _server.TimeProvider.GetTimestamp();
        var previous = Volatile.Read(ref _snapshot);
        if (previous.State != ServerState.Running) throw new UaException(UaStatusCodes.BadInvalidState, "The server is not running.");
        var pending = new UaServerStatusSnapshot(previous.StartTime, ServerState.Shutdown)
        {
            ShutdownStarted = started,
            ShutdownDelay = delay,
            Previous = previous,
            ShutdownReason = new("The server is resetting to its default configuration. Existing credentials may no longer work after restart.")
        };
        if (!ReferenceEquals(Interlocked.CompareExchange(ref _snapshot, pending, previous), previous))
            throw new UaException(UaStatusCodes.BadInvalidState, "The server lifecycle changed before reset admission.");
        return pending;
    }

    /// <summary>仅撤回本次尚未被真实停止替代的公告，不能让并发停机重新变为Running。</summary>
    internal void WithdrawReset(UaServerStatusSnapshot pending) => Interlocked.CompareExchange(ref _snapshot, pending.Previous!, pending);

    /// <summary>完整结构和单字段使用同一截止时间算法，墙钟调整不影响恢复宽限。</summary>
    private uint RemainingSeconds(UaServerStatusSnapshot snapshot)
    {
        if (snapshot.Previous == null) return 0;
        var remaining = snapshot.ShutdownDelay - _server.TimeProvider.GetElapsedTime(snapshot.ShutdownStarted);
        return remaining <= TimeSpan.Zero ? 0 : checked((uint)Math.Ceiling(remaining.TotalSeconds));
    }
    /// <summary>完整变量使用现有协议源生成编码器，不新增反射序列化路径。</summary>
    private UaDataValue ReadStatus() => new(new UaVariant(UaBuiltInType.ExtensionObject, UaMessageEncoding.EncodeExtension(Current)));
    /// <summary>字段直接执行源生成投影，不因读一个标量而分配完整状态结构。</summary>
    private UaDataValue ReadField(string path) => new(UaServerStatusLayout.Read(this, path));
}

/// <summary>监听代次和延后关机以单个不可变引用发布，读取不取得服务器生命周期锁。</summary>
internal sealed record UaServerStatusSnapshot(DateTime StartTime, ServerState State)
{
    /// <summary>只有延后关机状态持有上一代身份，失败撤回时以引用复核。</summary>
    internal UaServerStatusSnapshot? Previous { get; init; }
    /// <summary>关机宽限开始的单调时间戳，不使用UTC差值推算期限。</summary>
    internal long ShutdownStarted { get; init; }
    /// <summary>显式恢复宽限，普通生命周期状态保持零。</summary>
    internal TimeSpan ShutdownDelay { get; init; }
    /// <summary>状态与关机原因一起原子发布，防止完整状态读取撕裂。</summary>
    internal UaLocalizedText ShutdownReason { get; init; }
}
