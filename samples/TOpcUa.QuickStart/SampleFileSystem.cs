using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.QuickStart;

/// <summary>
/// 独立文件目录的真实TCP示例，包含分块传输、游标、原会话恢复及目录变更；不接入网关。
/// </summary>
internal static class SampleFileSystem
{
    /// <summary>文件正文跨三个整块和一个尾块，验证便利接口没有依赖单消息容纳整文件。</summary>
    private const int BlockSize = 4096;

    /// <summary>仅在显式父目录下创建本例独占子目录，示例结束后只删除已经为空的该目录。</summary>
    internal static async Task RunAsync(string endpoint, string artifactParent, CancellationToken cancellationToken)
    {
        var parent = Path.GetFullPath(artifactParent);
        if (!Directory.Exists(parent)) throw new ArgumentException("The sample artifact parent must already exist.", nameof(artifactParent));
        var directory = Path.Combine(parent, "opcua-files-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var provider = new UaPhysicalFileSystemProvider(directory, writable: true);
            await using var server = new UaServer(SampleModel.ApplicationUri);
            await using var mount = await server.MountFileSystemAsync(provider, new UaFileSystemOptions
            {
                Name = "SampleFiles",
                MaximumByteStringLength = BlockSize
            }, cancellationToken);
            byte[]? committed = null;
            var contentProvider = new UaContentFileProvider(ReadOnlyMemory<byte>.Empty, (content, _) =>
            {
                committed = content.ToArray();
                return ValueTask.CompletedTask;
            }, maximumBytes: BlockSize);
            await using var contentMount = await server.MountFileSystemAsync(contentProvider, new UaFileSystemOptions
            {
                Name = "Metadata.bin",
                ParentNodeId = UaNodeIds.Server,
                MaximumByteStringLength = BlockSize
            }, cancellationToken);
            var temporaryProvider = new SampleTemporaryFileProvider(directory);
            await using var temporaryTransfer = server.CreateTemporaryFileTransfer(temporaryProvider, new UaTemporaryFileTransferOptions
            {
                Name = "TemporaryTransfer",
                MaximumByteStringLength = BlockSize,
                MaximumFileSize = BlockSize * 4
            });
            await server.StartAsync(endpoint, cancellationToken);
            await using var first = new UaClient();
            await first.ConnectAsync(endpoint, cancellationToken);
            await first.OpenSessionAsync(cancellationToken);
            var files = new UaFileSystemClient(first, BlockSize);
            var folder = await files.CreateDirectoryAsync(mount.RootId, "incoming", cancellationToken);
            var created = await files.CreateFileAsync(folder, "payload.bin", requestOpen: true, cancellationToken);
            await files.WriteFileAsync(created.FileNodeId, created.FileHandle, new byte[] { 1 }, cancellationToken);
            await files.CloseFileAsync(created.FileNodeId, created.FileHandle, cancellationToken);
            var payload = new byte[BlockSize * 3 + 5];
            for (var index = 0; index < payload.Length; index++) payload[index] = unchecked((byte)(index * 17 + 5));
            using (var source = new MemoryStream(payload, writable: false))
                await files.UploadAsync(created.FileNodeId, source, cancellationToken);
            using (var downloaded = new MemoryStream())
            {
                await files.DownloadAsync(created.FileNodeId, downloaded, cancellationToken);
                if (!downloaded.ToArray().AsSpan().SequenceEqual(payload)) throw new InvalidOperationException("The downloaded file differs from the uploaded bytes.");
            }
            var handle = await files.OpenFileAsync(created.FileNodeId, UaFileOpenMode.Read | UaFileOpenMode.Write, cancellationToken);
            await files.SetPositionAsync(created.FileNodeId, handle, BlockSize - 1, cancellationToken);
            var crossing = await files.ReadFileAsync(created.FileNodeId, handle, 2, cancellationToken);
            if (!crossing.AsSpan().SequenceEqual(payload.AsSpan(BlockSize - 1, 2)))
                throw new InvalidOperationException("The positioned read did not preserve the exact bytes.");
            var token = first.AuthenticationToken;
            using var recovery = first.CaptureSessionRecovery();
            await first.DisposeAsync();
            await using var resumed = new UaClient();
            await resumed.ConnectAsync(endpoint, cancellationToken);
            await resumed.RecoverSessionAsync(recovery, cancellationToken);
            files = new UaFileSystemClient(resumed, BlockSize);
            if (resumed.AuthenticationToken != token || await files.GetPositionAsync(created.FileNodeId, handle, cancellationToken) != BlockSize + 1)
                throw new InvalidOperationException("File recovery did not preserve the original session, handle and cursor.");
            await files.SetPositionAsync(created.FileNodeId, handle, ulong.MaxValue, cancellationToken);
            if (await files.GetPositionAsync(created.FileNodeId, handle, cancellationToken) != (ulong)payload.Length)
                throw new InvalidOperationException("A position beyond EOF was not clamped to the file length.");
            await files.WriteFileAsync(created.FileNodeId, handle, new byte[] { 90, 91 }, cancellationToken);
            await files.CloseFileAsync(created.FileNodeId, handle, cancellationToken);
            Array.Resize(ref payload, payload.Length + 2);
            payload[^2] = 90;
            payload[^1] = 91;
            var copy = await files.MoveOrCopyAsync(folder, created.FileNodeId, mount.RootId, true, "copied.bin", cancellationToken);
            var moved = await files.MoveOrCopyAsync(folder, created.FileNodeId, mount.RootId, false, "moved.bin", cancellationToken);
            if (!File.ReadAllBytes(Path.Combine(directory, "copied.bin")).AsSpan().SequenceEqual(payload)
                || !File.ReadAllBytes(Path.Combine(directory, "moved.bin")).AsSpan().SequenceEqual(payload))
                throw new InvalidOperationException("Move or copy changed the physical file contents.");
            await files.DeleteAsync(mount.RootId, folder, cancellationToken);
            await files.DeleteAsync(mount.RootId, copy, cancellationToken);
            await files.DeleteAsync(mount.RootId, moved, cancellationToken);
            using (var source = new MemoryStream(new byte[] { 6, 7, 8 }, writable: false))
                await files.UploadAsync(contentMount.RootId, source, cancellationToken);
            if (committed == null || !committed.AsSpan().SequenceEqual(new byte[] { 6, 7, 8 }))
                throw new InvalidOperationException("The content file did not commit the exact uploaded bytes.");
            using (var content = new MemoryStream())
            {
                await files.DownloadAsync(contentMount.RootId, content, cancellationToken);
                if (!content.ToArray().AsSpan().SequenceEqual(committed))
                    throw new InvalidOperationException("The content file did not publish the committed snapshot.");
            }
            var temporary = new UaTemporaryFileTransferClient(resumed, temporaryTransfer.RootId,
                new UaTemporaryFileClientOptions { BlockSize = BlockSize });
            using (var source = new MemoryStream(payload, writable: false))
                await temporary.UploadAsync(source, payload.Length, cancellationToken: cancellationToken);
            await using (var abandoned = await temporary.GenerateForWriteAsync(cancellationToken: cancellationToken))
                await abandoned.WriteAsync(new byte[] { 99 }, cancellationToken);
            using (var downloaded = new MemoryStream())
            {
                await temporary.DownloadAsync(downloaded, payload.Length, cancellationToken: cancellationToken);
                if (!downloaded.ToArray().AsSpan().SequenceEqual(payload) || temporaryProvider.CommitCount != 1 || temporaryTransfer.OpenCount != 0)
                    throw new InvalidOperationException("The temporary transfer did not preserve the committed content and discard staging.");
            }
            await resumed.CloseSessionAsync(new CloseSessionRequest { DeleteSubscriptions = true }, cancellationToken);
            using var remaining = Directory.EnumerateFileSystemEntries(directory).GetEnumerator();
            if (mount.OpenCount != 0 || remaining.MoveNext())
                throw new InvalidOperationException("The file sample did not release its handles and entries.");
            Console.WriteLine("PASS: file TCP roundtrip preserved chunked bytes, the original session, handle and cursor; move, copy and delete left no entries.");
            Console.WriteLine("PASS: the content file bound below Server committed and published the exact memory snapshot.");
            Console.WriteLine("PASS: temporary disk staging committed the exact chunked payload, discarded the abandoned write and released every handle.");
        }
        finally
        {
            try { Directory.Delete(directory, recursive: false); }
            catch (IOException) { Console.Error.WriteLine("The owned sample directory is not empty and was retained for inspection: " + directory); }
        }
    }
}
