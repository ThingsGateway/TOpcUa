using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

namespace TGateway.OpcUa.Tests;

/// <summary>外部别名事件租约在准备、发布、替代和解绑失败期间共用明确的保留上限。</summary>
public sealed class AliasStoreLifetimeTests
{
    /// <summary>目录允许的一千零二十四份正常注册，失败租约同样占用这些名额。</summary>
    private const int MaximumStoreRegistrations = 1024;

    /// <summary>版本读取失败且后端拒绝解绑时，后续超额尝试必须在订阅事件之前拒绝。</summary>
    [Test]
    public async Task FailedPreparationsCannotRetainSubscriptionsBeyondTheBudget()
    {
        await using var server = new UaServer();
        var failure = new ApplicationException("The alias version is unavailable.");
        var store = new AliasNameStoreProbe(server.Aliases, UaNodeIds.TagVariables)
        {
            FailUnsubscribe = true,
            VersionHandler = _ => throw failure
        };
        try
        {
            for (var index = 0; index < MaximumStoreRegistrations; index++)
                Assert.That(Assert.Throws<ApplicationException>(() => server.Aliases.Stores.Register(store, Guid.NewGuid())), Is.SameAs(failure));
            Assert.That(store.Subscribers, Is.EqualTo(MaximumStoreRegistrations));
            for (var index = 0; index < 4; index++)
                Assert.That(Assert.Throws<UaException>(() => server.Aliases.Stores.Register(store, Guid.NewGuid()))!.StatusCode,
                    Is.EqualTo(UaStatusCodes.BadOutOfRange));
            Assert.That(store.Subscribers, Is.EqualTo(MaximumStoreRegistrations));
        }
        finally
        {
            store.FailUnsubscribe = false;
            await server.DisposeAsync();
        }
        Assert.That(store.Subscribers, Is.Zero);
    }

    /// <summary>满额目录仍允许原所有者替代，清理失败最多保留一份替代余量并阻止后续订阅。</summary>
    [Test]
    public async Task FullDirectoryAllowsOneReplacementWithoutUnboundedCleanupDebt()
    {
        await using var server = new UaServer();
        var store = new AliasNameStoreProbe(server.Aliases);
        var firstOwner = Guid.NewGuid();
        var leases = new List<UaAliasStoreRegistration>(MaximumStoreRegistrations);
        try
        {
            leases.Add(server.Aliases.Stores.Register(store, firstOwner, contributor: true));
            for (var index = 1; index < MaximumStoreRegistrations; index++)
                leases.Add(server.Aliases.Stores.Register(store, Guid.NewGuid(), contributor: true));
            store.FailUnsubscribe = true;
            Assert.That(Assert.Throws<UaException>(() => server.Aliases.Stores.Register(store, Guid.NewGuid(), contributor: true))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadOutOfRange));
            Assert.That(store.Subscribers, Is.EqualTo(MaximumStoreRegistrations));
            leases.Add(server.Aliases.Stores.Register(store, firstOwner, contributor: true));
            Assert.That(leases[0].ReleaseError, Is.TypeOf<InvalidOperationException>());
            Assert.That(store.Subscribers, Is.EqualTo(MaximumStoreRegistrations + 1));
            Assert.That(Assert.Throws<UaException>(() => server.Aliases.Stores.Register(store, firstOwner, contributor: true))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadOutOfRange));
            Assert.That(store.Subscribers, Is.EqualTo(MaximumStoreRegistrations + 1));
        }
        finally
        {
            store.FailUnsubscribe = false;
            foreach (var lease in leases) lease.Dispose();
            await server.DisposeAsync();
        }
        Assert.That(store.Subscribers, Is.Zero);
    }

    /// <summary>被外部版本读取阻塞的准备占用最后名额，另一个调用不能绕过它继续建立事件引用。</summary>
    [Test]
    public async Task PendingPreparationReservesItsSlotBeforeCallingTheBackend()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        await using var server = new UaServer();
        var failed = new AliasNameStoreProbe(server.Aliases, UaNodeIds.TagVariables)
        {
            FailUnsubscribe = true,
            VersionHandler = static _ => throw new ApplicationException("The alias version is unavailable.")
        };
        var waiting = new AliasNameStoreProbe(server.Aliases, UaNodeIds.TagVariables)
        {
            VersionHandler = _ => { entered.Set(); resume.Wait(timeout.Token); return null; }
        };
        Task<UaAliasStoreRegistration>? pending = null;
        try
        {
            for (var index = 1; index < MaximumStoreRegistrations; index++)
                Assert.Throws<ApplicationException>(() => server.Aliases.Stores.Register(failed, Guid.NewGuid()));
            pending = Task.Run(() => server.Aliases.Stores.Register(waiting, Guid.NewGuid()));
            entered.Wait(timeout.Token);
            Assert.That(Assert.Throws<UaException>(() => server.Aliases.Stores.Register(failed, Guid.NewGuid()))!.StatusCode,
                Is.EqualTo(UaStatusCodes.BadOutOfRange));
            Assert.That(failed.Subscribers, Is.EqualTo(MaximumStoreRegistrations - 1));
            Assert.That(waiting.Subscribers, Is.EqualTo(1));
            resume.Set();
            using var lease = await pending.WaitAsync(timeout.Token);
            Assert.That(await server.Aliases.Stores.FindAliasAsync(UaNodeIds.TagVariables, "%", cancellationToken: timeout.Token), Is.Empty);
        }
        finally
        {
            resume.Set();
            failed.FailUnsubscribe = false;
            if (pending != null)
                try { (await pending.WaitAsync(timeout.Token)).Dispose(); }
                catch (UaException) { }
            await server.DisposeAsync();
        }
        Assert.That(failed.Subscribers, Is.Zero);
        Assert.That(waiting.Subscribers, Is.Zero);
    }

    /// <summary>停机必须等待准备中的注册退出，拒绝迟到发布并释放同一事件处理器。</summary>
    [Test]
    public async Task ShutdownDrainsAPreparingRegistrationAndRemovesItsHandler()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        await using var server = new UaServer();
        var store = new AliasNameStoreProbe(server.Aliases, UaNodeIds.TagVariables)
        {
            VersionHandler = _ => { entered.Set(); resume.Wait(timeout.Token); return null; }
        };
        var pending = Task.Run(() => server.Aliases.Stores.Register(store, Guid.NewGuid()));
        try
        {
            entered.Wait(timeout.Token);
            Assert.That(store.Subscribers, Is.EqualTo(1));
            var stopping = server.DisposeAsync().AsTask();
            Assert.That(stopping.IsCompleted, Is.False);
            resume.Set();
            await Assert.ThrowsAsync<ObjectDisposedException>(async () => await pending.WaitAsync(timeout.Token));
            await stopping.WaitAsync(timeout.Token);
            Assert.That(store.Subscribers, Is.Zero);
            Assert.That(store.Unsubscriptions, Is.EqualTo(1));
            Assert.Throws<ObjectDisposedException>(() => server.Aliases.Stores.Register(store, Guid.NewGuid()));
        }
        finally
        {
            resume.Set();
            try { (await pending.WaitAsync(timeout.Token)).Dispose(); }
            catch (ObjectDisposedException) { }
            await server.DisposeAsync();
        }
    }

    /// <summary>同代租约的替代清理和宿主释放并发时，外部事件访问器只能执行一次。</summary>
    [Test]
    public async Task ReplacementAndDisposeShareOneUnsubscription()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        await using var server = new UaServer();
        var store = new AliasNameStoreProbe(server.Aliases)
        {
            UnsubscribeHandler = count => { if (count == 1) { entered.Set(); resume.Wait(timeout.Token); } }
        };
        var owner = Guid.NewGuid();
        var previous = server.Aliases.Stores.Register(store, owner, contributor: true);
        var replacing = Task.Run(() => server.Aliases.Stores.Register(store, owner, contributor: true));
        try
        {
            entered.Wait(timeout.Token);
            previous.Dispose();
            Assert.That(store.Unsubscriptions, Is.EqualTo(1));
            resume.Set();
            using var current = await replacing.WaitAsync(timeout.Token);
            Assert.That(store.Subscribers, Is.EqualTo(1));
        }
        finally
        {
            resume.Set();
            (await replacing.WaitAsync(timeout.Token)).Dispose();
            previous.Dispose();
        }
        Assert.That(store.Subscribers, Is.Zero);
    }

    /// <summary>宿主正在解绑时停机必须等待该访问器返回，不能再次调用或提前完成。</summary>
    [Test]
    public async Task ShutdownDrainsAnUnsubscriptionAlreadyInProgress()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        await using var server = new UaServer();
        var store = new AliasNameStoreProbe(server.Aliases)
        {
            UnsubscribeHandler = count => { if (count == 1) { entered.Set(); resume.Wait(timeout.Token); } }
        };
        var registration = server.Aliases.Stores.Register(store, Guid.NewGuid(), contributor: true);
        var releasing = Task.Run(registration.Dispose);
        Task? stopping = null;
        try
        {
            entered.Wait(timeout.Token);
            stopping = server.DisposeAsync().AsTask();
            var competingCleanup = Task.Run(() => server.Aliases.Stores.Register(store, Guid.NewGuid(), contributor: true));
            await Assert.ThrowsAsync<ObjectDisposedException>(async () => await competingCleanup.WaitAsync(timeout.Token));
            Assert.That(stopping.IsCompleted, Is.False);
            Assert.That(store.Unsubscriptions, Is.EqualTo(1));
            resume.Set();
            await releasing.WaitAsync(timeout.Token);
            await stopping.WaitAsync(timeout.Token);
            Assert.That(store.Subscribers, Is.Zero);
            Assert.That(store.Unsubscriptions, Is.EqualTo(1));
        }
        finally
        {
            resume.Set();
            await releasing.WaitAsync(timeout.Token);
            if (stopping != null) await stopping.WaitAsync(timeout.Token);
        }
    }
}
