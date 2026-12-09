using System;
using System.IO;
using System.Threading.Tasks;

using NUnit.Framework;

namespace TGateway.OpcUa.Tests;

/// <summary>验证关闭时移交内容缓冲仍遵守精确长度、只读快照和失败重试合同。</summary>
public sealed class ContentCommitBufferTests
{
    /// <summary>覆盖初始等长、截短、增长和清空，容量中的旧字节不得成为文件正文。</summary>
    [TestCase(1024, 1024)]
    [TestCase(1024, 333)]
    [TestCase(333, 1024)]
    [TestCase(1024, 0)]
    public async Task CommitPublishesOnlyLogicalBytes(int initialLength, int finalLength)
    {
        ReadOnlyMemory<byte> committed = default;
        var source = new byte[initialLength];
        source.AsSpan().Fill(9);
        var provider = new UaContentFileProvider(source, (content, _) =>
        {
            committed = content;
            return ValueTask.CompletedTask;
        }, maximumBytes: 2048);
        var stream = await provider.OpenAsync("", UaFileOpenMode.Write);
        stream.SetLength(finalLength);
        if (finalLength != 0) stream.WriteByte(25);
        await stream.DisposeAsync();
        Assert.That(committed.Length, Is.EqualTo(finalLength));
        if (finalLength != 0) Assert.That(committed.Span[0], Is.EqualTo(25));
        for (var index = 1; index < finalLength; index++)
            Assert.That(committed.Span[index], Is.EqualTo(index < initialLength ? 9 : 0));
        Assert.Throws<ObjectDisposedException>(() => stream.SetLength(1));
        Assert.Throws<ObjectDisposedException>(() => stream.WriteByte(7));
        await using var reader = await provider.OpenAsync("", UaFileOpenMode.Read);
        Assert.That(reader.Length, Is.EqualTo(finalLength));
        var downloaded = new byte[finalLength];
        Assert.That(await reader.ReadAsync(downloaded), Is.EqualTo(finalLength));
        Assert.That(downloaded, Is.EqualTo(committed.ToArray()));
    }

    /// <summary>异步提交失败后重试同一正文，关闭后的写入不能影响待提交或已经发布的数据。</summary>
    [TestCase(1024)]
    [TestCase(333)]
    public async Task FailedCommitRetriesTheSameFrozenBytes(int length)
    {
        var attempts = 0;
        ReadOnlyMemory<byte> first = default;
        var provider = new UaContentFileProvider(new byte[1024], async (content, _) =>
        {
            await Task.Yield();
            if (++attempts == 1)
            {
                first = content;
                throw new IOException("The content commit did not complete.");
            }
            Assert.That(content.Equals(first), Is.True);
            Assert.That(content.Length, Is.EqualTo(length));
            Assert.That(content.Span[0], Is.EqualTo(8));
        }, maximumBytes: 2048);
        var writer = await provider.OpenAsync("", UaFileOpenMode.Write);
        writer.SetLength(length);
        writer.WriteByte(8);
        await Assert.ThrowsAsync<IOException>(async () => await writer.DisposeAsync());
        Assert.Throws<ObjectDisposedException>(() => writer.WriteByte(99));
        await writer.DisposeAsync();
        Assert.That(attempts, Is.EqualTo(2));
        await using var reader = await provider.OpenAsync("", UaFileOpenMode.Read);
        Assert.That(reader.Length, Is.EqualTo(length));
        Assert.That(reader.ReadByte(), Is.EqualTo(8));
    }

    /// <summary>旧提交正文被外部只读持有时，后继写者仍拥有独立缓冲。</summary>
    [Test]
    public async Task NextWriterDoesNotMutatePreviousCommittedMemory()
    {
        ReadOnlyMemory<byte> previous = default;
        var provider = new UaContentFileProvider(new byte[1024], (content, _) =>
        {
            if (previous.IsEmpty) previous = content;
            return ValueTask.CompletedTask;
        }, maximumBytes: 2048);
        await using (var first = await provider.OpenAsync("", UaFileOpenMode.Write)) first.WriteByte(3);
        await using (var second = await provider.OpenAsync("", UaFileOpenMode.Write)) second.WriteByte(9);
        Assert.That(previous.Span[0], Is.EqualTo(3));
        await using var reader = await provider.OpenAsync("", UaFileOpenMode.Read);
        Assert.That(reader.ReadByte(), Is.EqualTo(9));
    }
}
