using System;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;
using TGateway.OpcUa.Verification;

namespace TGateway.OpcUa.Tests;

/// <summary>真实TCP验证NamespaceFile类型、源生成无参数导出、会话句柄及停止期间的实际资源排空。</summary>
public sealed class NamespaceFileTransportTests
{
    /// <summary>业务命名空间与文件正文采用独立可识别身份，不以空文件成功冒充完整往返。</summary>
    private const string ModelUri = "urn:namespace:file";

    /// <summary>旧读者保留旧正文，成功导出更新新读者和Size，失败和超额都保持已提交内容，卸载释放真实句柄。</summary>
    [Test]
    public async Task NamespaceExportPreservesOldReadersAndCommitsOnlySuccessfulBoundedContent()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = new UaServer(); server.AddressSpace.RegisterNamespace(ModelUri);
        var metadata = server.NamespaceMetadata.Set(new() { NamespaceUri = ModelUri, NamespaceVersion = "1" });
        var content = new UaContentFileProvider("namespace-one"u8.ToArray(), maximumBytes: 32, mimeType: "application/xml");
        var mode = 0; var calls = 0;
        var mount = await server.NamespaceMetadata.MountNamespaceFileAsync(ModelUri, content, (uri, token) =>
        {
            calls++; Assert.That(uri, Is.EqualTo(ModelUri)); token.ThrowIfCancellationRequested();
            if (mode == 1) throw new UaException(UaStatusCodes.BadResourceUnavailable, "The test export was rejected.");
            return ValueTask.FromResult<ReadOnlyMemory<byte>>(mode == 2 ? new byte[33] : "namespace-two"u8.ToArray());
        }, cancellationToken: timeout.Token);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient(); await client.ConnectAsync(endpoint, timeout.Token); await client.OpenSessionAsync(timeout.Token);
        await using var other = new UaClient(); await other.ConnectAsync(endpoint, timeout.Token); await other.OpenSessionAsync(timeout.Token);
        var namespaces = new UaNamespaceMetadataClient(client); var files = new UaFileSystemClient(client);
        var file = await namespaces.GetNamespaceFileAsync(metadata.NodeId, timeout.Token); Assert.That(file, Is.EqualTo(mount.RootId));
        Assert.That(server.AddressSpace.TryGetNode(file, out var fileNode), Is.True); Assert.That(fileNode!.TypeDefinition, Is.EqualTo(UaNodeIds.AddressSpaceFileType));
        var old = await files.OpenFileAsync(file, UaFileOpenMode.Read, timeout.Token);
        await namespaces.ExportNamespaceAsync(file, timeout.Token); Assert.That(calls, Is.EqualTo(1));
        Assert.That(Encoding.UTF8.GetString(await files.ReadFileAsync(file, old, 32, timeout.Token)), Is.EqualTo("namespace-one"));
        var current = await files.OpenFileAsync(file, UaFileOpenMode.Read, timeout.Token);
        Assert.That(Encoding.UTF8.GetString(await files.ReadFileAsync(file, current, 32, timeout.Token)), Is.EqualTo("namespace-two"));
        Assert.That(mount.OpenCount, Is.EqualTo(2));
        var otherFiles = new UaFileSystemClient(other);
        Assert.That((await Assert.ThrowsAsync<UaException>(async () => await otherFiles.ReadFileAsync(file, current, 32, timeout.Token)))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadInvalidState));
        mode = 1;
        Assert.That((await Assert.ThrowsAsync<UaException>(async () => await namespaces.ExportNamespaceAsync(file, timeout.Token)))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadResourceUnavailable));
        mode = 2;
        Assert.That((await Assert.ThrowsAsync<UaException>(async () => await namespaces.ExportNamespaceAsync(file, timeout.Token)))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadOutOfRange));
        var unchanged = await files.OpenFileAsync(file, UaFileOpenMode.Read, timeout.Token);
        Assert.That(Encoding.UTF8.GetString(await files.ReadFileAsync(file, unchanged, 32, timeout.Token)), Is.EqualTo("namespace-two"));
        Assert.That(Assert.Throws<UaException>(() => server.NamespaceMetadata.Remove(ModelUri))!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
        Assert.That(await server.NamespaceMetadata.UnmountNamespaceFileAsync(ModelUri), Is.True);
        Assert.That(mount.OpenCount, Is.Zero); Assert.That((await namespaces.GetNamespaceFileAsync(metadata.NodeId, timeout.Token)).IsNull, Is.True);
        Assert.That(await server.NamespaceMetadata.UnmountNamespaceFileAsync(ModelUri), Is.False);
        Assert.That(server.NamespaceMetadata.Remove(ModelUri), Is.True);
        await content.UpdateContentAsync("host-owned"u8.ToArray(), timeout.Token);
        Assert.That((await content.GetEntryAsync(string.Empty, timeout.Token)).Size, Is.EqualTo(10));
        var read = await client.ReadAsync(new ReadRequest { NodesToRead = new[] { new ReadValueId { NodeId = UaNodeIds.ServerArray, AttributeId = UaAttributeIds.Value } } }, timeout.Token);
        Assert.That((string[])read.Results![0].Value!.Value.Value!, Is.EqualTo(new[] { server.ApplicationUri }));
    }

    /// <summary>停机取消正在执行的导出并等待回调真正退出，再清理标准文件方法；借用provider不被服务器释放。</summary>
    [Test]
    public async Task ServerShutdownCancelsAndDrainsAnInFlightNamespaceExport()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = new UaServer(); server.AddressSpace.RegisterNamespace(ModelUri);
        server.NamespaceMetadata.Set(new() { NamespaceUri = ModelUri });
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var content = new UaContentFileProvider("before-stop"u8.ToArray());
        var mount = await server.NamespaceMetadata.MountNamespaceFileAsync(ModelUri, content, async (_, token) =>
        {
            entered.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); return ReadOnlyMemory<byte>.Empty; }
            finally { finished.TrySetResult(); }
        }, cancellationToken: timeout.Token);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient(); await client.ConnectAsync(endpoint, timeout.Token); await client.OpenSessionAsync(timeout.Token);
        var call = new UaNamespaceMetadataClient(client).ExportNamespaceAsync(mount.RootId, timeout.Token).AsTask();
        await entered.Task.WaitAsync(timeout.Token);
        await server.DisposeAsync().AsTask().WaitAsync(timeout.Token);
        Assert.That(finished.Task.IsCompletedSuccessfully, Is.True); Assert.That(mount.OpenCount, Is.Zero);
        Assert.That(server.AddressSpace.TryGetNode(mount.RootId, out _), Is.False);
        await Assert.ThatAsync(async () => await call, Throws.Exception);
        await content.UpdateContentAsync("still-owned"u8.ToArray(), timeout.Token);
        Assert.That((await content.GetEntryAsync(string.Empty, timeout.Token)).Size, Is.EqualTo(11));
    }

    /// <summary>未发布、可写provider、重复和非法预算均在创建额外挂载之前拒绝，失败后同一命名空间可以正常恢复。</summary>
    [Test]
    public async Task RejectedMountsReleaseTheirReservationsAndDoNotDeleteTheirMetadata()
    {
        await using var server = new UaServer(); server.AddressSpace.RegisterNamespace(ModelUri);
        var provider = new UaContentFileProvider(new byte[] { 1 });
        Assert.That((await Assert.ThrowsAsync<UaException>(async () => await server.NamespaceMetadata.MountNamespaceFileAsync(ModelUri, provider)))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadNotFound));
        var metadata = server.NamespaceMetadata.Set(new() { NamespaceUri = ModelUri });
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await server.NamespaceMetadata.MountNamespaceFileAsync(ModelUri, provider,
            options: new() { MaximumOpenFiles = 0 }));
        var writable = new UaContentFileProvider(ReadOnlyMemory<byte>.Empty, static (_, _) => ValueTask.CompletedTask);
        await Assert.ThrowsAsync<ArgumentException>(async () => await server.NamespaceMetadata.MountNamespaceFileAsync(ModelUri, writable));
        var mount = await server.NamespaceMetadata.MountNamespaceFileAsync(ModelUri, provider);
        Assert.That((await Assert.ThrowsAsync<UaException>(async () => await server.NamespaceMetadata.MountNamespaceFileAsync(ModelUri, provider)))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadNodeIdExists));
        Assert.That(server.AddressSpace.TryGetNode(metadata.NodeId, out _), Is.True);
        Assert.That(await server.NamespaceMetadata.UnmountNamespaceFileAsync(ModelUri), Is.True);
        Assert.That(server.AddressSpace.TryGetNode(mount.RootId, out _), Is.False);
        var restored = await server.NamespaceMetadata.MountNamespaceFileAsync(ModelUri, provider);
        Assert.That(server.AddressSpace.TryGetNode(restored.RootId, out _), Is.True);
    }

    /// <summary>慢导出已经进入宿主后失去会话、权限或原文件身份时，迟到正文不能覆盖后端，卸载保留外部替代节点。</summary>
    [TestCase("closed-session")]
    [TestCase("revoked-permission")]
    [TestCase("replaced-file")]
    public async Task LateExportCannotCommitAfterItsOriginalAuthorityWasLost(string change)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = new UaServer(); server.AddressSpace.RegisterNamespace(ModelUri);
        server.NamespaceMetadata.Set(new() { NamespaceUri = ModelUri });
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var content = new UaContentFileProvider("original"u8.ToArray());
        var mount = await server.NamespaceMetadata.MountNamespaceFileAsync(ModelUri, content, async (_, _) =>
        {
            entered.TrySetResult(); await resume.Task.WaitAsync(timeout.Token); return "late-result"u8.ToArray();
        }, cancellationToken: timeout.Token);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient(); await client.ConnectAsync(endpoint, timeout.Token); await client.OpenSessionAsync(timeout.Token);
        var pending = new UaNamespaceMetadataClient(client).ExportNamespaceAsync(mount.RootId, timeout.Token).AsTask();
        await entered.Task.WaitAsync(timeout.Token);
        UaNode? replacement = null;
        try
        {
            if (change == "closed-session") await client.CloseSessionAsync(new CloseSessionRequest(), timeout.Token);
            else if (change == "revoked-permission") server.NamespaceMetadata.Set(new() { NamespaceUri = ModelUri,
                DefaultRolePermissions = new[] { new RolePermissionType { RoleId = UaNodeIds.WellKnownRoleAnonymous,
                    Permissions = PermissionType.Browse | PermissionType.Read } } });
            else
            {
                replacement = new(mount.RootId, NodeClass.Object, new(0, "NamespaceFile"), new("external replacement"), typeDefinition: UaNodeIds.AddressSpaceFileType);
                server.AddressSpace.ApplyUpdate(new(addedNodes: new[] { replacement }, removedNodes: new[] { mount.RootId }));
            }
        }
        finally { resume.TrySetResult(); }
        var failure = await Assert.ThrowsAsync<UaException>(async () => await pending);
        Assert.That(failure!.StatusCode, Is.EqualTo(change == "closed-session" ? UaStatusCodes.BadSessionClosed
            : change == "revoked-permission" ? UaStatusCodes.BadUserAccessDenied : UaStatusCodes.BadNotFound));
        await using (var stream = await content.OpenAsync(string.Empty, UaFileOpenMode.Read, timeout.Token))
        {
            var bytes = new byte[32]; var read = await stream.ReadAsync(bytes, timeout.Token);
            Assert.That(Encoding.UTF8.GetString(bytes, 0, read), Is.EqualTo("original"));
        }
        Assert.That(await server.NamespaceMetadata.UnmountNamespaceFileAsync(ModelUri), Is.True);
        if (replacement != null)
        {
            Assert.That(server.AddressSpace.TryGetNode(replacement.NodeId, out var current), Is.True);
            Assert.That(current, Is.SameAs(replacement));
        }
        else
        {
            server.NamespaceMetadata.Set(new() { NamespaceUri = ModelUri });
            var next = await server.NamespaceMetadata.MountNamespaceFileAsync(ModelUri, content, static (_, _) => ValueTask.FromResult<ReadOnlyMemory<byte>>("recovered"u8.ToArray()));
            await using var other = new UaClient(); await other.ConnectAsync(endpoint, timeout.Token); await other.OpenSessionAsync(timeout.Token);
            await new UaNamespaceMetadataClient(other).ExportNamespaceAsync(next.RootId, timeout.Token);
            Assert.That((await content.GetEntryAsync(string.Empty, timeout.Token)).Size, Is.EqualTo(9));
        }
    }
}
