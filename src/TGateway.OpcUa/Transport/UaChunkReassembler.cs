using System;
using System.Buffers;
using System.Collections.Generic;

namespace TGateway.OpcUa;

/// <summary>
/// 按请求标识重组已验证的明文分块，对全部在途正文共享内存预算。
/// </summary>
internal sealed class UaChunkReassembler
{
    /// <summary>
    /// 同时保留的未完成请求上限，空正文也占用一个请求名额。
    /// </summary>
    private const int MaximumIncompleteMessages = 128;

    /// <summary>
    /// 单个正文包含最终块在内的分块数上限，防止空块无限续接。
    /// </summary>
    internal const int DefaultMaximumChunks = 1024;

    /// <summary>常用两帧以内的正文使用单槽分桶池，避免线程切换让共享池为每个工作线程留下大数组。</summary>
    private const int MaximumCachedBodyLength = 128 * 1024;

    /// <summary>每个尺寸最多保留一份常用正文，超过上限的租赁由共享池处理。</summary>
    private static readonly ArrayPool<byte> BodyBuffers = ArrayPool<byte>.Create(MaximumCachedBodyLength, 1);

    /// <summary>小型重组统一使用有界正文池，大消息沿用共享池的几何增长容量。</summary>
    internal static byte[] RentBody(int length) => length <= MaximumCachedBodyLength
        ? BodyBuffers.Rent(length) : ArrayPool<byte>.Shared.Rent(length);

    /// <summary>按真实租赁尺寸归还原池，成功、取消及异常出口均清除完整数组。</summary>
    internal static void ReturnBody(byte[] buffer)
    {
        if (buffer.Length <= MaximumCachedBodyLength) BodyBuffers.Return(buffer, clearArray: true);
        else ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
    }

    /// <summary>
    /// 一个连接内尚未完成的分块序列。
    /// </summary>
    private readonly Dictionary<uint, UaPartialMessage> _partial = new();

    /// <summary>
    /// 消息与整个重组集合共享的字节上限。
    /// </summary>
    private readonly int _maximumBytes;

    /// <summary>建立物理连接时固定的单条消息块数上限，不能靠空块绕过字节预算。</summary>
    private readonly int _maximumChunks;

    /// <summary>
    /// 全部在途重组当前保存的有效字节。
    /// </summary>
    private int _bytes;

    /// <summary>
    /// 配置重组预算，完整单块消息直接借用其自有输入。
    /// </summary>
    internal UaChunkReassembler(int maximumBytes, int maximumChunks = DefaultMaximumChunks)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maximumBytes);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumChunks, 1);
        _maximumBytes = maximumBytes;
        _maximumChunks = maximumChunks;
    }

    /// <summary>
    /// 返回完整消息正文；中间块返回空引用，空正文仍以有效 Memory 表示。
    /// </summary>
    internal ReadOnlyMemory<byte>? Append(UaTcpMessageType type, byte chunk, uint requestId, ReadOnlyMemory<byte> payload)
        => Append(type, chunk, requestId, payload, false, out _);

    /// <summary>仅稳定独占明文允许保留分段；普通入口仍复制前缀并交付连续独占正文。</summary>
    internal ReadOnlyMemory<byte>? Append(UaTcpMessageType type, byte chunk, uint requestId, ReadOnlyMemory<byte> payload,
        bool retainSegments, out ReadOnlySequence<byte>? segments)
        => Append(type, chunk, requestId, payload, retainSegments, false, out segments, out _);

    /// <summary>同步消费者可以接管池化完整正文，调用方必须在解码完成或失败后归还返回的数组。</summary>
    internal ReadOnlyMemory<byte>? Append(UaTcpMessageType type, byte chunk, uint requestId, ReadOnlyMemory<byte> payload,
        bool retainSegments, bool borrowCompletion, out ReadOnlySequence<byte>? segments, out byte[]? buffer)
    {
        segments = null;
        buffer = null;
        if (!_partial.TryGetValue(requestId, out var pending))
        {
            if (payload.Length > _maximumBytes)
                throw new UaException(UaStatusCodes.BadTcpMessageTooLarge, "UA message exceeds the reassembly limit.");
            if (chunk == 'F')
                return payload;
            if (payload.Length > _maximumBytes - _bytes)
                throw new UaException(UaStatusCodes.BadTcpMessageTooLarge, "UA chunk sequence exceeds the reassembly limits.");
            if (_partial.Count >= MaximumIncompleteMessages)
                throw new UaException(UaStatusCodes.BadOutOfMemory, "Too many incomplete UA messages.");
            pending = new UaPartialMessage(type, retainSegments, borrowCompletion);
        }
        if (pending.Type != type || pending.RetainsSegments != retainSegments || pending.BorrowsCompletion != borrowCompletion
            || pending.Chunks >= _maximumChunks || payload.Length > _maximumBytes - _bytes)
            throw new UaException(UaStatusCodes.BadTcpMessageTooLarge, "UA chunk sequence exceeds the reassembly limits.");
        if (chunk == 'F')
        {
            if (retainSegments)
            {
                segments = pending.CompleteSegments(payload);
                Discard(requestId);
                return null;
            }
            ReadOnlyMemory<byte> completed = borrowCompletion ? pending.CompleteBorrowed(payload.Span, out buffer) : pending.Complete(payload.Span);
            Discard(requestId);
            return completed;
        }
        try
        {
            if (retainSegments) pending.AppendSegment(payload);
            else pending.Append(payload.Span);
            if (pending.Chunks == 0)
                _partial.Add(requestId, pending);
            pending.Chunks++;
            _bytes += payload.Length;
            return null;
        }
        catch
        {
            if (pending.Chunks == 0) pending.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 中止或完成一个请求时释放其重组引用与共享预算。
    /// </summary>
    internal void Discard(uint requestId)
    {
        if (_partial.Remove(requestId, out var pending))
        {
            _bytes -= pending.Length;
            pending.Dispose();
        }
    }

    /// <summary>
    /// 连接结束时清空全部未完成消息，不能跨连接代次复用。
    /// </summary>
    internal void Clear()
    {
        foreach (var pending in _partial.Values)
        {
            pending.Dispose();
        }
        _partial.Clear();
        _bytes = 0;
    }
}
