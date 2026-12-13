using System;
using System.Buffers;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 检查点控制器验证真实异步准入顺序、恢复保护、保存失败诊断和停机刷盘，不用等待日志安排并发。
/// </summary>
public sealed class DurablePersistenceTests
{
    /// <summary>
    /// 只有取得单写者许可后才能捕获状态，排队取消不编码，最终存储提交顺序与捕获顺序一致。
    /// </summary>
    [Test]
    public async Task SavesSerializeCaptureAndCommitAndCancelledWaitersDoNotCapture()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new ControlledDurableStore
        {
            BeforeSave = async (bytes, token) =>
        {
            if (bytes.Span[0] != 1) return;
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
        }
        };
        var captures = 0;
        using var persistence = Controller(store, () => new[] { (byte)Interlocked.Increment(ref captures) });
        await persistence.RestoreAsync(timeout.Token);
        var first = persistence.SaveAsync(timeout.Token).AsTask();
        await entered.Task.WaitAsync(timeout.Token);
        var second = persistence.SaveAsync(timeout.Token).AsTask();
        using var cancelled = new CancellationTokenSource();
        var waiting = persistence.SaveAsync(cancelled.Token).AsTask();
        cancelled.Cancel();
        await Assert.CatchAsync<OperationCanceledException>(async () => await waiting);
        Assert.That(captures, Is.EqualTo(1));
        Assert.That(store.Writes, Is.Empty);
        release.TrySetResult();
        await Task.WhenAll(first, second).WaitAsync(timeout.Token);
        Assert.That(captures, Is.EqualTo(2));
        Assert.That(store.Writes.Select(bytes => bytes.Single()), Is.EqualTo(new byte[] { 1, 2 }));
    }

    /// <summary>
    /// 正常停止等待已接纳写入，再捕获最后状态一次；停止期间和完成后的新调用均不能重新保存。
    /// </summary>
    [Test]
    public async Task StopWaitsForTheWriterThenCommitsTheFinalSnapshotAndClosesAdmission()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new ControlledDurableStore
        {
            BeforeSave = async (bytes, token) =>
        {
            if (bytes.Span[0] != 1) return;
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
        }
        };
        var captures = 0;
        using var persistence = Controller(store, () => new[] { (byte)Interlocked.Increment(ref captures) });
        await persistence.RestoreAsync(timeout.Token);
        persistence.Start();
        var first = persistence.SaveAsync(timeout.Token).AsTask();
        await entered.Task.WaitAsync(timeout.Token);
        var stopped = persistence.StopAsync().AsTask();
        Assert.That(stopped.IsCompleted, Is.False);
        release.TrySetResult();
        await Task.WhenAll(first, stopped).WaitAsync(timeout.Token);
        Assert.That(store.Writes.Select(bytes => bytes.Single()), Is.EqualTo(new byte[] { 1, 2 }));
        await persistence.StopAsync();
        Assert.That(store.Writes, Has.Length.EqualTo(2));
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await persistence.SaveAsync(default));
        Assert.Throws<ObjectDisposedException>(() => persistence.Start());
    }

    /// <summary>
    /// 尚未恢复或恢复失败的控制器禁止保存，避免损坏或未读档案被新的空目录覆盖，修复后仍可重试恢复。
    /// </summary>
    [TestCase(false, TestName = "DurableRestoreFailure_Load")]
    [TestCase(true, TestName = "DurableRestoreFailure_Validation")]
    public async Task FailedRestorationCannotOverwriteThePriorCheckpointAndCanRetry(bool validation)
    {
        var store = new ControlledDurableStore();
        await store.SaveAsync(new byte[] { 19 });
        var fail = true;
        if (!validation) store.BeforeLoad = _ => fail ? ValueTask.FromException(new IOException("Storage unavailable.")) : ValueTask.CompletedTask;
        var restored = 0;
        using var persistence = Controller(store, () => new byte[] { 20 }, bytes =>
        {
            if (validation && fail) throw new InvalidDataException("Invalid checkpoint.");
            Assert.That(bytes.Span[0], Is.EqualTo(19));
            restored++;
        });
        await Assert.ThrowsAsync<UaException>(async () => await persistence.SaveAsync(default));
        if (validation) await Assert.ThrowsAsync<InvalidDataException>(async () => await persistence.RestoreAsync(default));
        else await Assert.ThrowsAsync<IOException>(async () => await persistence.RestoreAsync(default));
        await Assert.ThrowsAsync<UaException>(async () => await persistence.SaveAsync(default));
        Assert.That(store.Writes, Has.Length.EqualTo(1));
        fail = false;
        await persistence.RestoreAsync(default);
        Assert.That(restored, Is.EqualTo(1));
        await persistence.SaveAsync(default);
        Assert.That((await store.LoadAsync()).Span[0], Is.EqualTo(20));
    }

    /// <summary>
    /// 捕获、容量和存储异常都记录可见诊断并保留前次提交；下一次成功清除当前错误但保留累计失败次数。
    /// </summary>
    [TestCase("capture", TestName = "DurableCheckpointFailure_Capture")]
    [TestCase("capacity", TestName = "DurableCheckpointFailure_Capacity")]
    [TestCase("store", TestName = "DurableCheckpointFailure_Store")]
    public async Task CaptureAndStoreFailuresRemainVisibleUntilARealCommitSucceeds(string fault)
    {
        var clock = new HandshakeClock();
        var store = new ControlledDurableStore();
        var fail = false;
        if (fault == "store") store.BeforeSave = (_, _) => fail ? ValueTask.FromException(new IOException("Write failed.")) : ValueTask.CompletedTask;
        using var persistence = new UaSubscriptionPersistence(new UaDurableSubscriptionOptions
        { Store = store, MaximumSnapshotBytes = 64, CheckpointInterval = int.MaxValue }, output =>
        {
            if (fail && fault == "capture") throw new InvalidOperationException("Capture failed.");
            output.Write(new byte[fail && fault == "capacity" ? 65 : 8]);
        }, _ => { }, clock);
        await persistence.RestoreAsync(default);
        await persistence.SaveAsync(default);
        var original = persistence.Status.LastCheckpoint;
        clock.Advance(TimeSpan.FromSeconds(1));
        fail = true;
        await Assert.CatchAsync<Exception>(async () => await persistence.SaveAsync(default));
        Assert.That(persistence.Status.LastCheckpoint, Is.EqualTo(original));
        Assert.That(persistence.Status.Failures, Is.EqualTo(1));
        Assert.That(persistence.Status.LastError, Is.Not.Empty);
        Assert.That(store.Writes, Has.Length.EqualTo(1));
        fail = false;
        await persistence.SaveAsync(default);
        Assert.That(persistence.Status.LastCheckpoint, Is.EqualTo(clock.GetUtcNow().UtcDateTime));
        Assert.That(persistence.Status.Failures, Is.EqualTo(1));
        Assert.That(persistence.Status.LastError, Is.Null);
        Assert.That(store.Writes, Has.Length.EqualTo(2));
    }

    /// <summary>
    /// 停机的最终保存失败必须向等待者报告，同时保持关闭准入；失败不能被Dispose吞掉而冒充已刷盘。
    /// </summary>
    [Test]
    public async Task FinalCheckpointFailureIsReportedAndTheStoppedControllerCannotRestart()
    {
        var store = new ControlledDurableStore();
        using var persistence = Controller(store, () => new byte[] { 17 });
        await persistence.RestoreAsync(default);
        persistence.Start();
        await persistence.SaveAsync(default);
        store.BeforeSave = (_, _) => ValueTask.FromException(new IOException("Final write failed."));
        await Assert.ThrowsAsync<IOException>(async () => await persistence.StopAsync());
        Assert.That(persistence.Status.Failures, Is.EqualTo(1));
        Assert.That(store.Writes, Has.Length.EqualTo(1));
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await persistence.SaveAsync(default));
    }

    /// <summary>
    /// 无真实持久订阅时控制器不创建活跃调度，已完成空恢复也不能在停止时制造额外存储写入。
    /// </summary>
    [Test]
    public async Task EmptyInactiveControllerStopsWithoutCapturingOrWriting()
    {
        var store = new ControlledDurableStore();
        var captures = 0;
        using var persistence = Controller(store, () => { captures++; return new byte[] { 1 }; });
        await persistence.RestoreAsync(default);
        await persistence.StopAsync();
        Assert.That(captures, Is.Zero);
        Assert.That(store.Writes, Is.Empty);
    }

    /// <summary>
    /// 加载尚未结束时取消或停止都不能提交恢复回调，停止等待读取释放，取消后仍可重新恢复并保存。
    /// </summary>
    [TestCase(false, TestName = "DurableLoadInterleaving_CancelThenRetry")]
    [TestCase(true, TestName = "DurableLoadInterleaving_StopThenRelease")]
    public async Task CancelOrStopDuringLoadCannotRestoreOrOverwriteTheStoredState(bool stop)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new ControlledDurableStore();
        await store.SaveAsync(new byte[] { 19 }, timeout.Token);
        store.BeforeLoad = async token => { entered.TrySetResult(); await release.Task.WaitAsync(token); };
        var restores = 0;
        using var persistence = Controller(store, () => new byte[] { 20 }, _ => restores++);
        var loading = persistence.RestoreAsync(cancellation.Token).AsTask();
        await entered.Task.WaitAsync(timeout.Token);
        var stopping = stop ? persistence.StopAsync().AsTask() : Task.CompletedTask;
        if (stop) Assert.That(stopping.IsCompleted, Is.False);
        else cancellation.Cancel();
        release.TrySetResult();
        if (stop) await Assert.ThrowsAsync<ObjectDisposedException>(async () => await loading);
        else await Assert.CatchAsync<OperationCanceledException>(async () => await loading);
        await stopping.WaitAsync(timeout.Token);
        Assert.That(restores, Is.Zero);
        Assert.That(store.Writes.Select(bytes => bytes.Single()), Is.EqualTo(new byte[] { 19 }));
        if (stop) await Assert.ThrowsAsync<ObjectDisposedException>(async () => await persistence.RestoreAsync(timeout.Token));
        else
        {
            store.BeforeLoad = null;
            await persistence.RestoreAsync(timeout.Token);
            Assert.That(restores, Is.EqualTo(1));
            await persistence.SaveAsync(timeout.Token);
            Assert.That((await store.LoadAsync(timeout.Token)).Span[0], Is.EqualTo(20));
        }
    }

    /// <summary>
    /// 控制器使用真实存储合同和长后台周期，测试同步仅来自存储自己的屏障。
    /// </summary>
    private static UaSubscriptionPersistence Controller(IUaDurableSubscriptionStore store, Func<byte[]> capture,
        Action<ReadOnlyMemory<byte>>? restore = null) => new(new UaDurableSubscriptionOptions
        { Store = store, CheckpointInterval = int.MaxValue }, output => output.Write(capture()), restore ?? (static _ => { }), new HandshakeClock());
}
