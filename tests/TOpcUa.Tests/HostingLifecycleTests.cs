using System;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Hosting;

namespace TOpcUa.Tests;

/// <summary>直接验证Client/Server共用的生命周期拥有者，覆盖重复、取消、错误合并及在途排空。</summary>
public sealed class HostingLifecycleTests
{
    /// <summary>重复启动和停止共享动作结果，DI多个引用最终释放只执行一次底层副作用。</summary>
    [Test]
    public async Task ConcurrentLifecycleCallsShareActionsAndReleaseExactlyOnce()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var resource = new HostingProbe();
        var owner = new UaHostedInstance<HostingProbe>("probe", resource, async (value, token) =>
        {
            Interlocked.Increment(ref value.Starts); value.Entered.TrySetResult(); await value.Resume.Task.WaitAsync(token);
        }, (value, token) => { Interlocked.Increment(ref value.Closes); return ValueTask.CompletedTask; }, 1000);
        try
        {
            var starting = owner.StartAsync(timeout.Token); await resource.Entered.Task.WaitAsync(timeout.Token);
            var repeated = owner.StartAsync(timeout.Token); Assert.That(repeated, Is.SameAs(starting));
            Assert.That(resource.Starts, Is.EqualTo(1)); resource.Resume.TrySetResult(); await starting;
            var stopping = owner.StopAsync(CancellationToken.None); var second = owner.StopAsync(CancellationToken.None);
            Assert.That(second, Is.SameAs(stopping)); await stopping;
            await owner.DisposeAsync(); await owner.DisposeAsync();
            Assert.That(resource.Closes, Is.EqualTo(1)); Assert.That(resource.Releases, Is.EqualTo(1));
            Assert.Throws<InvalidOperationException>(() => owner.StartAsync(timeout.Token));
        }
        finally { resource.Resume.TrySetResult(); await owner.DisposeAsync(); }
    }

    /// <summary>停止取消初始化但不抢先Dispose；调用者放弃等待后最终Dispose仍等待原回调完整退场。</summary>
    [Test]
    public async Task CancelledStopWaitDoesNotDisposeAnInFlightStartup()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var resource = new HostingProbe();
        var owner = new UaHostedInstance<HostingProbe>("probe", resource, async (value, token) =>
        {
            Interlocked.Increment(ref value.Starts); using var registration = token.Register(() => value.Cancelled.TrySetResult());
            value.Entered.TrySetResult(); await value.Resume.Task.WaitAsync(timeout.Token); token.ThrowIfCancellationRequested();
        }, (value, token) => { Interlocked.Increment(ref value.Closes); return ValueTask.CompletedTask; }, 1000);
        var starting = owner.StartAsync(timeout.Token);
        try
        {
            await resource.Entered.Task.WaitAsync(timeout.Token);
            using var abandoned = new CancellationTokenSource(); abandoned.Cancel();
            await Assert.ThrowsAsync<TaskCanceledException>(async () => await owner.StopAsync(abandoned.Token));
            await resource.Cancelled.Task.WaitAsync(timeout.Token);
            var disposing = owner.DisposeAsync().AsTask();
            Assert.That(disposing.IsCompleted, Is.False); Assert.That(resource.Releases, Is.Zero);
            resource.Resume.TrySetResult();
            await Assert.ThrowsAsync<TaskCanceledException>(async () => await starting); await disposing.WaitAsync(timeout.Token);
            Assert.That(resource.Closes, Is.Zero); Assert.That(resource.Releases, Is.EqualTo(1));
        }
        finally { resource.Resume.TrySetResult(); try { await starting; } catch (OperationCanceledException) { } await owner.DisposeAsync(); }
    }

    /// <summary>停止先于启动时只释放构造资源，后继Start不能让已停止的实例产生外部行为。</summary>
    [Test]
    public async Task StopBeforeStartReleasesTheConstructedResourceWithoutCallingProtocols()
    {
        var resource = new HostingProbe();
        await using var owner = new UaHostedInstance<HostingProbe>("probe", resource, (value, token) =>
        {
            Interlocked.Increment(ref value.Starts); return ValueTask.CompletedTask;
        }, (value, token) => { Interlocked.Increment(ref value.Closes); return ValueTask.CompletedTask; }, 1000);
        await owner.StopAsync(CancellationToken.None);
        Assert.That(resource.Starts, Is.Zero); Assert.That(resource.Closes, Is.Zero); Assert.That(resource.Releases, Is.EqualTo(1));
        Assert.Throws<InvalidOperationException>(() => owner.StartAsync(CancellationToken.None));
    }

    /// <summary>初始化失败自动释放资源，重复Start保持原失败，不自行重试可能有副作用的初始化。</summary>
    [Test]
    public async Task FailedStartupCleansUpAndPreservesTheOriginalResult()
    {
        var resource = new HostingProbe(); var failure = new InvalidOperationException("Startup failed.");
        await using var owner = new UaHostedInstance<HostingProbe>("probe", resource, (value, token) =>
        {
            Interlocked.Increment(ref value.Starts); return ValueTask.FromException(failure);
        }, null, 1000);
        var starting = owner.StartAsync(CancellationToken.None);
        Assert.That(await Assert.ThrowsAsync<InvalidOperationException>(async () => await starting), Is.SameAs(failure));
        Assert.That(owner.StartAsync(CancellationToken.None), Is.SameAs(starting));
        Assert.That(resource.Starts, Is.EqualTo(1)); Assert.That(resource.Releases, Is.EqualTo(1));
        await owner.StopAsync(CancellationToken.None); Assert.That(resource.Releases, Is.EqualTo(1));
    }

    /// <summary>关闭失败也必须最终释放；错误按实际顺序保留，不能靠finally中的后一个异常覆盖前一个。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task ShutdownFailuresPreserveCloseAndReleaseResults(bool failRelease)
    {
        var release = new ApplicationException("Release failed."); var close = new InvalidOperationException("Close failed.");
        var resource = new HostingProbe { ReleaseFailure = failRelease ? release : null };
        var owner = new UaHostedInstance<HostingProbe>("probe", resource, (value, token) => ValueTask.CompletedTask,
            (value, token) => { Interlocked.Increment(ref value.Closes); return ValueTask.FromException(close); }, 1000);
        await owner.StartAsync(CancellationToken.None);
        if (failRelease)
        {
            var error = await Assert.ThrowsAsync<AggregateException>(async () => await owner.StopAsync(CancellationToken.None));
            Assert.That(error!.InnerExceptions, Is.EqualTo(new Exception[] { close, release }));
            await Assert.ThrowsAsync<AggregateException>(async () => await owner.DisposeAsync());
        }
        else
        {
            Assert.That(await Assert.ThrowsAsync<InvalidOperationException>(async () => await owner.StopAsync(CancellationToken.None)), Is.SameAs(close));
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await owner.DisposeAsync());
        }
        Assert.That(resource.Closes, Is.EqualTo(1)); Assert.That(resource.Releases, Is.EqualTo(1));
    }

    /// <summary>初始化和释放同时失败时保留两个原始异常，后继停止仍可观察唯一释放的失败。</summary>
    [Test]
    public async Task StartupAndCleanupFailuresAreBothObservable()
    {
        var startup = new InvalidOperationException("Startup failed."); var cleanup = new ApplicationException("Cleanup failed.");
        var resource = new HostingProbe { ReleaseFailure = cleanup };
        var owner = new UaHostedInstance<HostingProbe>("probe", resource, (value, token) => ValueTask.FromException(startup), null, 1000);
        var error = await Assert.ThrowsAsync<AggregateException>(async () => await owner.StartAsync(CancellationToken.None));
        Assert.That(error!.InnerExceptions, Is.EqualTo(new Exception[] { startup, cleanup }));
        Assert.That(await Assert.ThrowsAsync<ApplicationException>(async () => await owner.DisposeAsync()), Is.SameAs(cleanup));
        Assert.That(resource.Releases, Is.EqualTo(1));
    }

    /// <summary>已取消的启动不会执行业务委托；即使没有开始协议，构造资源仍须释放。</summary>
    [Test]
    public async Task PreCancelledStartupDoesNotInvokeTheProtocolAndStillReleases()
    {
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel(); var resource = new HostingProbe();
        await using var owner = new UaHostedInstance<HostingProbe>("probe", resource, (value, token) =>
        {
            Interlocked.Increment(ref value.Starts); return ValueTask.CompletedTask;
        }, null, 1000);
        await Assert.ThrowsAsync<TaskCanceledException>(async () => await owner.StartAsync(cancelled.Token));
        Assert.That(resource.Starts, Is.Zero); Assert.That(resource.Releases, Is.EqualTo(1));
    }

    /// <summary>优雅关闭的独立期限不能无限等候Session对端，耗尽后实际资源仍被回收且超时可观察。</summary>
    [Test]
    public async Task GracefulShutdownTimeoutStillReleasesTheResource()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)); var resource = new HostingProbe();
        var owner = new UaHostedInstance<HostingProbe>("probe", resource, (value, token) => ValueTask.CompletedTask,
            async (value, token) => { Interlocked.Increment(ref value.Closes); await Task.Delay(Timeout.Infinite, token); }, 100);
        await owner.StartAsync(timeout.Token);
        await Assert.ThrowsAsync<TaskCanceledException>(async () => await owner.StopAsync(timeout.Token));
        Assert.That(resource.Closes, Is.EqualTo(1)); Assert.That(resource.Releases, Is.EqualTo(1));
        await Assert.ThrowsAsync<TaskCanceledException>(async () => await owner.DisposeAsync());
    }
}
