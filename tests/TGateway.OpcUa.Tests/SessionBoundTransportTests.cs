using System;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>客户端捕获原逻辑会话后不会将多步骤资源操作转发给后来创建的会话。</summary>
public sealed class SessionBoundTransportTests
{
    /// <summary>无会话不能捕获；原会话终结后旧绑定拒绝，新的真实会话仍可正常读写。</summary>
    [Test]
    public async Task CapturedSessionRejectsSuccessorAuthenticationWithoutAffectingItsFiles()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var empty = new UaClient();
        var absent = Assert.Throws<UaException>(() => empty.CaptureSession());
        Assert.That(absent!.StatusCode, Is.EqualTo(UaStatusCodes.BadSessionClosed));
        await using var fixture = await FileSystemFixture.CreateAsync(timeout.Token);
        var captured = fixture.Client.CaptureSession();
        var oldFiles = new UaFileSystemClient(captured);
        var created = await oldFiles.CreateFileAsync(fixture.Mount.RootId, "owned.bin", true, timeout.Token);
        await oldFiles.WriteFileAsync(created.FileNodeId, created.FileHandle, new byte[] { 4, 6 }, timeout.Token);
        var originalToken = fixture.Client.AuthenticationToken;
        await fixture.Client.CloseSessionAsync(new CloseSessionRequest(), timeout.Token);
        await fixture.Client.OpenSessionAsync(timeout.Token);
        Assert.That(fixture.Client.AuthenticationToken, Is.Not.EqualTo(originalToken));
        var stale = await Assert.ThrowsAsync<UaException>(async () => await oldFiles.CloseFileAsync(created.FileNodeId, created.FileHandle, timeout.Token));
        Assert.That(stale!.StatusCode, Is.EqualTo(UaStatusCodes.BadSessionClosed));
        var freshFiles = new UaFileSystemClient(fixture.Client.CaptureSession());
        var handle = await freshFiles.OpenFileAsync(created.FileNodeId, UaFileOpenMode.Read, timeout.Token);
        Assert.That(await freshFiles.ReadFileAsync(created.FileNodeId, handle, 8, timeout.Token), Is.EqualTo(new byte[] { 4, 6 }));
        await freshFiles.CloseFileAsync(created.FileNodeId, handle, timeout.Token);
        Assert.That(fixture.Mount.OpenCount, Is.Zero);
    }
}
