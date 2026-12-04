using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace TGateway.OpcUa.Tests;

/// <summary>测试自身拥有的暂存后端，记录真实流退出及实际提交，故障通过宿主公开回调合同注入。</summary>
internal sealed class TemporaryFileProvider : IUaTemporaryFileProvider
{
    /// <summary>已发布内容只在成功Commit后替换，各生成流保持自己的副本。</summary>
    internal byte[] Content { get; set; } = new byte[] { 1, 2, 3, 4, 5 };

    /// <summary>允许测试在真实生成入口安排确定性屏障，不修改生产状态。</summary>
    internal Func<bool, UaVariant, CancellationToken, ValueTask<Stream>>? Generate { get; set; }

    /// <summary>可在提交入口失败或暂停，流所有权仍由生产传输管理。</summary>
    internal Func<Stream, UaVariant, CancellationToken, ValueTask>? Commit { get; set; }

    /// <summary>物理关闭前的测试屏障，不能以提前增加计数冒充资源退出。</summary>
    internal Func<ValueTask>? BeforeDispose { get; set; }

    /// <summary>只读生成的真实调用次数。</summary>
    internal int Reads;

    /// <summary>写入生成的真实调用次数。</summary>
    internal int Writes;

    /// <summary>实际进入提交回调的次数，含明确失败的尝试。</summary>
    internal int Commits;

    /// <summary>完成实际Dispose的流数量。</summary>
    internal int Closed;

    /// <summary>关闭故障只发生在实际释放之前，可证明生产配额不会提前归还。</summary>
    internal int DisposeFailures;

    /// <summary>最近一次生成选项，用于验证协议Variant未被错误转换或丢弃。</summary>
    internal UaVariant LastOptions;

    /// <summary>返回独立读快照，或调用测试拥有的异步生成边界。</summary>
    public ValueTask<Stream> GenerateForReadAsync(UaVariant options, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Reads);
        LastOptions = options;
        return Generate != null ? Generate(false, options, cancellationToken) : ValueTask.FromResult<Stream>(new TemporaryFileStream(this, Content));
    }

    /// <summary>写暂存从空流开始，不提前修改已发布Content。</summary>
    public ValueTask<Stream> GenerateForWriteAsync(UaVariant options, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Writes);
        LastOptions = options;
        return Generate != null ? Generate(true, options, cancellationToken) : ValueTask.FromResult<Stream>(new TemporaryFileStream(this));
    }

    /// <summary>读取实际暂存流后发布独立正文，测试回调失败时不会修改旧值。</summary>
    public async ValueTask CommitAsync(Stream content, UaVariant options, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Commits);
        if (Commit != null) await Commit(content, options, cancellationToken);
        using var copy = new MemoryStream();
        await content.CopyToAsync(copy, cancellationToken);
        Content = copy.ToArray();
    }
}
