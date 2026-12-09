using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>停机与真实持久提交、激活互斥共同验证，旧文件和仍由调用方拥有的盐散列保持原值。</summary>
public sealed class UserManagementStopStoreTests
{
    /// <summary>线程同步只设失败上界，不用延迟猜测进入阶段。</summary>
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(10);
    /// <summary>每例独占的目录只创建在明确传入的任务产物根中。</summary>
    private string _directory = null!, _path = null!, _root = null!;

    /// <summary>沿用凭据存储回归的显式产物配置，不触及系统账户目录。</summary>
    [SetUp]
    public void CreateDirectory()
    {
        var artifacts = Environment.GetEnvironmentVariable("OPCUA_ARTIFACTS")
            ?? throw new InvalidOperationException("Run credential lifetime tests with an explicit OPCUA_ARTIFACTS directory.");
        _root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(artifacts))!, "user-management-stop-tests"));
        _directory = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        _path = Path.Combine(_directory, "users.json");
    }

    /// <summary>所有服务器先退出，清理时再核对绝对路径仍属于该例的任务目录。</summary>
    [TearDown]
    public void DeleteDirectory()
    {
        if (_directory == null) return;
        if (!Path.GetFullPath(_directory).StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The credential lifetime directory escaped its task root.");
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    /// <summary>最终文件准备后的授权回调重入停止，租约待提交退出才归还，未提交候选和旧文件均保持原合同。</summary>
    [Test]
    public async Task ReentrantStopReleasesCredentialRootAfterPreparedWriteUnwinds()
    {
        await using var server = new UaServer();
        var users = server.EnableUserManagement(Options());
        users.AddUser("admin", UserManagementTests.InitialPassword);
        var references = UserManagementLifetimeTests.AddAndObserve(users, "retained");
        var original = File.ReadAllBytes(_path);
        var checks = 0;
        var prepared = false;
        var identity = UserManagementTests.Proof(users, "admin");
        var context = UserManagementTests.Context(server, identity, () =>
        {
            if (++checks != 3) return;
            prepared = Directory.EnumerateFiles(_directory, "*.tmp").Any();
            users.Stop();
            AssertLeaseHeld();
            UserManagementLifetimeTests.Collect();
            UserManagementLifetimeTests.AssertReferenced(references, true);
        });

        var result = await UserManagementTests.Call(server, context, UaUserManagementIds.AddUserInstanceId,
            UserManagementTests.S("late"), UserManagementTests.S(UserManagementTests.InitialPassword),
            UaVariant.FromUInt32(0), UserManagementTests.S(null));
        Assert.That(prepared, Is.True);
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.BadSessionClosed));
        Assert.That(identity.Check(), Is.EqualTo(UaStatusCodes.BadSessionClosed));
        Assert.That(File.ReadAllBytes(_path), Is.EqualTo(original));
        Assert.That(Directory.EnumerateFiles(_directory, "*.tmp"), Is.Empty);
        Assert.Throws<ObjectDisposedException>(() => users.GetUsers());

        UserManagementLifetimeTests.Collect();
        UserManagementLifetimeTests.AssertReferenced(references, false);
        await using var successor = new UaServer();
        var restored = successor.EnableUserManagement(Options());
        Assert.That(restored.GetUsers().Select(static user => user.UserName), Is.EqualTo(new[] { "admin", "retained" }));
        Assert.That(UserManagementTests.Proof(restored, "retained").Check(), Is.EqualTo(UaStatusCodes.Good));
        GC.KeepAlive(users);
        GC.KeepAlive(server);
    }

    /// <summary>已经进入激活提交的回调阻止停止归还租约；停止状态立即拒绝新认证，旧凭据不被原地擦除。</summary>
    [Test]
    public async Task StopWaitsForAdmittedActivationWithoutClearingItsCredential()
    {
        await using var server = new UaServer();
        var users = server.EnableUserManagement(Options());
        users.AddUser("active", UserManagementTests.InitialPassword);
        var original = File.ReadAllBytes(_path);
        var identity = UserManagementTests.Proof(users, "active");
        var credential = identity.Record!.Credential;
        var salt = (byte[])credential.Salt.Clone();
        var hash = (byte[])credential.Hash.Clone();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var activated = 0;
        var active = Task.Factory.StartNew(() => users.CommitActivation(identity, () =>
        {
            entered.Set();
            if (!release.Wait(WaitTimeout)) throw new TimeoutException("The activation callback was not released.");
            Interlocked.Increment(ref activated);
        }), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Task? stopping = null;
        try
        {
            Assert.That(entered.Wait(WaitTimeout), Is.True);
            stopping = Task.Factory.StartNew(users.Stop, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Assert.That(SpinWait.SpinUntil(() => identity.Check() == UaStatusCodes.BadSessionClosed, WaitTimeout), Is.True);
            Assert.That(stopping.IsCompleted, Is.False);
            AssertLeaseHeld();
            UserManagementLifetimeTests.AssertAuthenticationRejected(users, "active");
            Assert.That(credential.Salt, Is.EqualTo(salt));
            Assert.That(credential.Hash, Is.EqualTo(hash));
        }
        finally
        {
            release.Set();
            await active.WaitAsync(WaitTimeout);
            if (stopping != null) await stopping.WaitAsync(WaitTimeout);
        }

        Assert.That(activated, Is.EqualTo(1));
        Assert.That(credential.Salt, Is.EqualTo(salt));
        Assert.That(credential.Hash, Is.EqualTo(hash));
        Assert.That(UaUserCredential.Verify(credential, UserManagementTests.InitialPassword, Options()), Is.True);
        Assert.That(File.ReadAllBytes(_path), Is.EqualTo(original));
        Assert.Throws<ObjectDisposedException>(() => users.CommitActivation(identity, () => activated++));
        Assert.That(activated, Is.EqualTo(1));
        await using var successor = new UaServer();
        Assert.That(UserManagementTests.Proof(successor.EnableUserManagement(Options()), "active").Check(), Is.EqualTo(UaStatusCodes.Good));
        GC.KeepAlive(identity);
        GC.KeepAlive(users);
        GC.KeepAlive(server);
    }

    /// <summary>独占租约仍在使用时，实际文件打开必须失败，不能仅由任务状态推断资源尚未归还。</summary>
    private void AssertLeaseHeld()
    {
        Assert.Throws<IOException>(() =>
        {
            using var lease = new FileStream(_path + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        });
    }

    /// <summary>仅改变本例的文件位置和既有最低合法工作因子，生产默认值保持原样。</summary>
    private UaUserManagementOptions Options() => new()
    {
        CredentialFile = _path,
        PasswordIterations = UaUserCredential.MinimumIterations
    };
}
