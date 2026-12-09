using System;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Threading.Tasks;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>经真实账户创建和认证观察停机目录根，显式区分管理器持有与调用方保留的旧证明。</summary>
public sealed class UserManagementLifetimeTests
{
    /// <summary>使用默认文本预算内的非驻留说明，使弱引用可以识别独立账户正文。</summary>
    private const int DescriptionCharacters = 4096;

    /// <summary>单独停止管理器或处置服务器后，保留原服务器和管理器仍不应保留无人使用的凭据。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task StopReleasesUnownedCredentialsWhileManagerIsRetained(bool disposeServer)
    {
        await using var server = new UaServer();
        var users = server.EnableUserManagement(UserManagementTests.Options());
        var references = AddAndObserve(users, "retained");
        Collect();
        AssertReferenced(references, true);

        if (disposeServer) await server.DisposeAsync();
        else users.Stop();
        users.Stop();
        AssertAuthenticationRejected(users, "retained");
        Assert.Throws<ObjectDisposedException>(() => users.GetUsers());
        Assert.Throws<ObjectDisposedException>(() => users.AddUser("late", UserManagementTests.InitialPassword));
        Assert.Throws<ObjectDisposedException>(() => users.RemoveUser("retained"));

        Collect();
        AssertReferenced(references, false);
        GC.KeepAlive(users);
        GC.KeepAlive(server);
    }

    /// <summary>停机只解除管理器的根，不擦除调用方仍在验证的旧凭据；调用方退出后才可回收。</summary>
    [Test]
    public async Task RetainedProofKeepsItsCredentialIntactUntilOwnerReturns()
    {
        await using var server = new UaServer();
        var users = server.EnableUserManagement(UserManagementTests.Options());
        var references = RetainProofAcrossStop(users);
        Collect();
        AssertReferenced(references, false);
        GC.KeepAlive(users);
        GC.KeepAlive(server);
    }

    /// <summary>在独立调用帧内构造账户并丢弃认证证明，外层只拿到弱引用。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static UserCredentialReferences AddAndObserve(UaUserManager users, string name)
    {
        users.AddUser(name, UserManagementTests.InitialPassword, description: new string('x', DescriptionCharacters));
        return Observe(UserManagementTests.Proof(users, name));
    }

    /// <summary>从认证返回的原记录捕获弱引用，不访问私有字段或复制被测正文。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static UserCredentialReferences Observe(UaUserSessionIdentity identity)
    {
        var user = identity.Record!;
        return new(new(user), new(user.Credential), new(user.Credential.Salt), new(user.Credential.Hash), new(user.Credential.Description!));
    }

    /// <summary>使用与实际建号相同的密码确认停止拒绝认证，临时编码字节在断言后清除。</summary>
    internal static void AssertAuthenticationRejected(UaUserManager users, string name)
    {
        var password = UaUserCredential.Utf8.GetBytes(UserManagementTests.InitialPassword);
        try { Assert.That(users.Authenticate(name, password), Is.Null); }
        finally { CryptographicOperations.ZeroMemory(password); }
    }

    /// <summary>在独立断言帧内读取弱目标，防止上一次存活检查的临时强引用跨过下一次收集。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void AssertReferenced(UserCredentialReferences references, bool expected)
    {
        Assert.That(references.User.TryGetTarget(out _), Is.EqualTo(expected), nameof(references.User));
        Assert.That(references.Credential.TryGetTarget(out _), Is.EqualTo(expected), nameof(references.Credential));
        Assert.That(references.Salt.TryGetTarget(out _), Is.EqualTo(expected), nameof(references.Salt));
        Assert.That(references.Hash.TryGetTarget(out _), Is.EqualTo(expected), nameof(references.Hash));
        Assert.That(references.Description.TryGetTarget(out _), Is.EqualTo(expected), nameof(references.Description));
    }

    /// <summary>功能回归显式完成两轮收集；性能测量中的自然GC窗口不调用此方法。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void Collect()
    {
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
    }

    /// <summary>原证明在整个停机与核对期间显式存活，返回后外层不再保留任何凭据强引用。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static UserCredentialReferences RetainProofAcrossStop(UaUserManager users)
    {
        users.AddUser("retained", UserManagementTests.InitialPassword, description: new string('x', DescriptionCharacters));
        var identity = UserManagementTests.Proof(users, "retained");
        var credential = identity.Record!.Credential;
        var salt = (byte[])credential.Salt.Clone();
        var hash = (byte[])credential.Hash.Clone();
        var references = Observe(identity);

        users.Stop();
        Assert.That(identity.Check(), Is.EqualTo(UaStatusCodes.BadSessionClosed));
        Assert.That(credential.Salt, Is.EqualTo(salt));
        Assert.That(credential.Hash, Is.EqualTo(hash));
        Assert.That(UaUserCredential.Verify(credential, UserManagementTests.InitialPassword, UserManagementTests.Options()), Is.True);
        Collect();
        AssertReferenced(references, true);
        GC.KeepAlive(identity);
        return references;
    }
}
