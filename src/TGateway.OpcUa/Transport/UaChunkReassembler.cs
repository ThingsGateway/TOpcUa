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
    private const int MaximumChunks = 1024;

    /// <summary>
    /// 一个连接内尚未完成的分块序列。
    /// </summary>
    private readonly Dictionary<uint, UaPartialMessage> _partial = new();

    /// <summary>
    /// 消息与整个重组集合共享的字节上限。
    /// </summary>
    private readonly int _maximumBytes;

    /// <summary>
    /// 全部在途重组当前保存的有效字节。
    /// </summary>
    private int _bytes;

    /// <summary>
    /// 配置重组预算，完整单块消息直接借用其自有输入。
    /// </summary>
    internal UaChunkReassembler(int maximumBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maximumBytes);
        _maximumBytes = maximumBytes;
    }

    /// <summary>
    /// 返回完整消息正文；中间块返回空引用，空正文仍以有效 Memory 表示。
    /// </summary>
    internal ReadOnlyMemory<byte>? Append(UaTcpMessageType type, byte chunk, uint requestId, ReadOnlyMemory<byte> payload)
        => Append(type, chunk, requestId, payload, false, out _);

    /// <summary>仅稳定独占明文允许保留分段；普通入口仍复制前缀并交付连续独占正文。</summary>
    internal ReadOnlyMemory<byte>? Append(UaTcpMessageType type, byte chunk, uint requestId, ReadOnlyMemory<byte> payload,
        bool retainSegments, out ReadOnlySequence<byte>? segments)
    {
        segments = null;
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
            pending = new UaPartialMessage(type, retainSegments);
        }
        if (pending.Type != type || pending.RetainsSegments != retainSegments || pending.Chunks >= MaximumChunks || payload.Length > _maximumBytes - _bytes)
            throw new UaException(UaStatusCodes.BadTcpMessageTooLarge, "UA chunk sequence exceeds the reassembly limits.");
        if (chunk == 'F')
        {
            if (retainSegments)
            {
                segments = pending.CompleteSegments(payload);
                Discard(requestId);
                return null;
            }
            var completed = pending.Complete(payload.Span);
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
