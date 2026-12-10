using System;
using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;

using TUtility;

namespace TGateway.OpcUa;

/// <summary>
/// 串行拥有订阅检查点的恢复、后台保存与停机刷盘，不持有会话锁执行存储I/O。
/// </summary>
internal sealed class UaSubscriptionPersistence : IDisposable
{
    /// <summary>
    /// 存储及容量在管理器创建时固定，存储释放仍由宿主负责。
    /// </summary>
    private readonly UaDurableSubscriptionOptions _options;

    /// <summary>
    /// 管理器在状态锁内将一致快照编码到当前提交独占的目标。
    /// </summary>
    private readonly Action<IBufferWriter<byte>> _capture;

    /// <summary>连续提交最多保留一个容量不超过 4 KiB 的空编码缓冲。</summary>
    private const int MaximumRetainedCheckpointCapacity = 4096;

    /// <summary>空闲时可供下次提交使用，已交给存储的正文由持有单写者许可的提交独占。</summary>
    private ArrayBufferWriter<byte>? _checkpointBuffer;

    /// <summary>
    /// 恢复回调负责完整校验后一次提交目录，不把部分订阅暴露给监听器。
    /// </summary>
    private readonly Action<ReadOnlyMemory<byte>> _restore;

    /// <summary>
    /// 检查点观测时间与所在服务器使用同一时间来源。
    /// </summary>
    private readonly TimeProvider _clock;

    /// <summary>
    /// 单写者许可覆盖快照取得及提交，较早调用不能在较新检查点之后覆盖存储。
    /// </summary>
    private readonly SemaphoreSlim _writer = new(1, 1);

    /// <summary>
    /// 准入、恢复完成和停止调度共享此锁，存储等待期间不持有它。
    /// </summary>
    private readonly object _gate = new();

    /// <summary>
    /// 只有存在持久订阅后才登记后台保存；TimerX等待异步回调且保持默认非重入。
    /// </summary>
    private TimerX? _timer;

    /// <summary>
    /// 首次恢复完成后才能保存；停机撤销后不能由迟到方法重新启动后台任务。
    /// </summary>
    private bool _restored, _active, _stopped;

    /// <summary>
    /// 写入观测不参与协议成功判断，后台失败保持可见且不删除前次检查点。
    /// </summary>
    private long _failures, _lastCheckpointTicks;

    /// <summary>
    /// 最近一次保存错误供宿主诊断，后继成功清除此错误但保留累计失败数。
    /// </summary>
    private string? _lastError;

    /// <summary>
    /// 绑定实际状态所有者与独立存储，此时尚不加载档案或创建后台任务。
    /// </summary>
    internal UaSubscriptionPersistence(UaDurableSubscriptionOptions options, Action<IBufferWriter<byte>> capture,
        Action<ReadOnlyMemory<byte>> restore, TimeProvider clock)
    {
        options.Validate();
        _options = options;
        _capture = capture;
        _restore = restore;
        _clock = clock;
    }

    /// <summary>
    /// 宿主可区分最后成功检查点、累计失败和当前错误，不把后台接纳当成落盘成功。
    /// </summary>
    internal UaDurableSubscriptionStatus Status => new(
        Interlocked.Read(ref _lastCheckpointTicks) is var ticks && ticks != 0 ? new DateTime(ticks, DateTimeKind.Utc) : null,
        Interlocked.Read(ref _failures), Volatile.Read(ref _lastError));

    /// <summary>
    /// 监听前仅恢复一次；取消、读取失败或校验失败不允许后续保存覆盖尚未成功恢复的档案。
    /// </summary>
    internal async ValueTask RestoreAsync(CancellationToken cancellationToken)
    {
        await _writer.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_stopped, this);
                if (_restored) return;
            }
            var checkpoint = await _options.Store.LoadAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (checkpoint.Length > _options.MaximumSnapshotBytes)
                throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The durable checkpoint exceeds the server snapshot budget.");
            lock (_gate) ObjectDisposedException.ThrowIf(_stopped, this);
            if (!checkpoint.IsEmpty) _restore(checkpoint);
            lock (_gate)
            {
                _restored = true;
                if (!checkpoint.IsEmpty && !_stopped) StartCore();
            }
        }
        finally { _writer.Release(); }
    }

    /// <summary>
    /// 标准方法在提交持久模式前核对恢复已完成，不能把未读取的旧档案当成空目录覆盖。
    /// </summary>
    internal void RequireReady()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_stopped, this);
            if (!_restored)
                throw new UaException(UaStatusCodes.BadInvalidState, "Durable subscriptions require successful checkpoint restoration before use.");
        }
    }

    /// <summary>
    /// 持久模式提交后启动本服务器唯一保存任务，重复请求复用原有调度器。
    /// </summary>
    internal void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_stopped, this);
            StartCore();
        }
    }

    /// <summary>
    /// 已持有准入锁时登记可等待异步回调，不创建独立线程或命名调度器。
    /// </summary>
    private void StartCore()
    {
        _active = true;
        _timer ??= new TimerX(TickAsync, null, _options.CheckpointInterval, _options.CheckpointInterval);
    }

    /// <summary>
    /// 显式检查点等待实际提交；排队后再次核对停止，取消不冒充已经提交的成功。
    /// </summary>
    internal async ValueTask SaveAsync(CancellationToken cancellationToken)
    {
        await _writer.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_stopped, this);
                if (!_restored)
                    throw new UaException(UaStatusCodes.BadInvalidState, "The durable checkpoint has not been restored.");
            }
            cancellationToken.ThrowIfCancellationRequested();
            await CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally { _writer.Release(); }
    }

    /// <summary>
    /// 后台失败只更新可观察诊断；普通订阅继续工作，强制检查点及停机仍向调用方传播失败。
    /// </summary>
    [SuppressMessage("Roslynator", "RCS1075:Avoid empty catch clause that catches System.Exception", Justification = "提交失败已记录为可观察诊断，后台保存应继续后续周期而不影响普通订阅。")]
    private async ValueTask TickAsync(object? state)
    {
        try { await SaveAsync(default).ConfigureAwait(false); }
        catch (ObjectDisposedException) { }
        catch (Exception) { }
    }

    /// <summary>
    /// 单次提交先检查实际编码长度，成功后才更新观测时间；任何保存失败保留准确错误。
    /// </summary>
    private async ValueTask CommitAsync(CancellationToken cancellationToken)
    {
        var buffer = Interlocked.Exchange(ref _checkpointBuffer, null) ?? new ArrayBufferWriter<byte>();
        try
        {
            _capture(buffer);
            if (buffer.WrittenCount > _options.MaximumSnapshotBytes)
                throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The durable checkpoint exceeds its configured byte budget.");
            await _options.Store.SaveAsync(buffer.WrittenMemory, cancellationToken).ConfigureAwait(false);
            Interlocked.Exchange(ref _lastCheckpointTicks, _clock.GetUtcNow().UtcTicks);
            Volatile.Write(ref _lastError, null);
        }
        catch (Exception error)
        {
            Interlocked.Increment(ref _failures);
            Volatile.Write(ref _lastError, error.Message);
            throw;
        }
        finally
        {
            if (buffer.Capacity <= MaximumRetainedCheckpointCapacity)
            {
                buffer.Clear();
                lock (_gate)
                {
                    if (!_stopped) _checkpointBuffer = buffer;
                }
            }
        }
    }

    /// <summary>
    /// 停止准入及后续调度，再等待已接纳写入；最后在管理器清空状态前强制保存一次。
    /// </summary>
    internal async ValueTask StopAsync()
    {
        Dispose();
        await _writer.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_restored && _active)
            {
                await CommitAsync(default).ConfigureAwait(false);
                _active = false;
            }
        }
        finally { _writer.Release(); }
    }

    /// <summary>
    /// 同步释放只撤销后续保存，不拥有或释放宿主存储；正常停机另行等待强制检查点。
    /// </summary>
    public void Dispose()
    {
        lock (_gate)
        {
            _stopped = true;
            _checkpointBuffer = null;
            _timer?.Dispose();
            _timer = null;
        }
    }
}

/// <summary>
/// 持久化观测按最后成功提交与当前失败分别暴露，不包含认证秘密或检查点正文。
/// </summary>
/// <param name="LastCheckpoint">最后提交的UTC时刻，尚未成功保存时为空。</param>
/// <param name="Failures">本服务器实例累计失败次数。</param>
/// <param name="LastError">最近未恢复的存储错误，成功后清空。</param>
public readonly record struct UaDurableSubscriptionStatus(DateTime? LastCheckpoint, long Failures, string? LastError);
