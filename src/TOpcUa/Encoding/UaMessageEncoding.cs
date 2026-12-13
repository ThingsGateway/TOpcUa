using System;
using System.Buffers;
using System.Runtime.InteropServices;
using System.Threading;

using TOpcUa.Protocol;

using TouchSocket.Core;

namespace TOpcUa;

/// <summary>
/// 服务与 ExtensionObject 的显式静态编码边界，不进行运行时程序集扫描。
/// </summary>
public static class UaMessageEncoding
{
    /// <summary>
    /// 与 ByteBlock 的最小租赁容量保持一致，小消息不因逐字段写入反复扩容。
    /// </summary>
    private const int InitialBufferCapacity = 1024;

    /// <summary>
    /// 大扩展正文按六十四KiB独占段交付，使常用历史页避免反复分配大对象堆数组。
    /// </summary>
    private const int OwnedBodySegmentLength = 64 * 1024;

    /// <summary>
    /// 仅保留一个已清空的最小正文缓冲，租出时原子摘除；并发编码各自独占缓冲。
    /// </summary>
    private static ByteBlock? _cachedBuffer;

    /// <summary>仅识别标准命名空间中已有静态编解码器的数据类型，编码节点和厂商同号节点不属于此范围。</summary>
    public static bool HasStandardDataType(UaNodeId dataTypeId) => dataTypeId.NamespaceIndex == 0
        && dataTypeId.Kind == 0 && UaJsonProtocolCodec.BinaryEncodingForDataType(dataTypeId.NumericIdentifier) != 0;

    /// <summary>仅在自定义解码结果为坏状态时复核原始标准消息，完整正文及响应头一致才确认对端错误。</summary>
    internal static bool MatchesServiceError(ref UaBinaryReader source, uint encodingId, uint handle, uint status)
    {
        try
        {
            var response = UaProtocolCodec.Decode(encodingId, ref source) as IUaServiceResponse;
            source.EnsureEnd();
            return response?.ResponseHeader is { } header && header.RequestHandle == handle && header.ServiceResult == status;
        }
        catch (UaException)
        {
            return false;
        }
    }

    /// <summary>
    /// 编码类型编号及正文，返回自有数组用于跨异步传输。
    /// </summary>
    public static byte[] EncodeMessage(IUaEncodable value, UaEncodingLimits? limits = null)
    {
        var buffer = EncodeMessageBuffer(value, limits);
        try
        {
            return buffer.Span.ToArray();
        }
        finally
        {
            ReturnEncodingBuffer(buffer);
        }
    }

    /// <summary>
    /// 将类型编号和正文完整写入独占缓冲，失败时清空归还，成功时由内部发送者在消费结束后归还。
    /// </summary>
    internal static ByteBlock EncodeMessageBuffer(IUaEncodable value, UaEncodingLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(value);
        var buffer = RentEncodingBuffer();
        try
        {
            var writer = new UaBinaryWriter(buffer, limits);
            writer.WriteNodeId(new UaNodeId(value.BinaryEncodingId));
            value.Encode(ref writer);
            return buffer;
        }
        catch
        {
            ReturnEncodingBuffer(buffer);
            throw;
        }
    }

    /// <summary>
    /// 使用本次调用独占的头编码标准请求，不回写调用方的共享请求对象。
    /// </summary>
    public static byte[] EncodeRequest(IUaServiceRequest request, RequestHeader requestHeader, UaEncodingLimits? limits = null)
    {
        var buffer = EncodeRequestBuffer(request, requestHeader, limits);
        try
        {
            return buffer.Span.ToArray();
        }
        finally
        {
            ReturnEncodingBuffer(buffer);
        }
    }

    /// <summary>
    /// 完整编码后转移独占缓冲给内部发送者，失败时清空归还，成功时必须在最后一次消费后归还。
    /// </summary>
    internal static ByteBlock EncodeRequestBuffer(IUaServiceRequest request, RequestHeader requestHeader, UaEncodingLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(requestHeader);
        var buffer = RentEncodingBuffer();
        try
        {
            var writer = new UaBinaryWriter(buffer, limits);
            writer.WriteNodeId(new UaNodeId(request.BinaryEncodingId));
            request.Encode(ref writer, requestHeader);
            return buffer;
        }
        catch
        {
            ReturnEncodingBuffer(buffer);
            throw;
        }
    }

    /// <summary>
    /// 标准请求直接编码头快照，外部请求使用独立的请求头对象。发送者负责归还返回的缓冲区。
    /// </summary>
    internal static ByteBlock EncodeRequestBuffer(IUaServiceRequest request, in UaRequestHeaderSnapshot requestHeader, UaEncodingLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        var buffer = RentEncodingBuffer();
        try
        {
            WriteRequest(request, in requestHeader, buffer, limits);
            return buffer;
        }
        catch
        {
            ReturnEncodingBuffer(buffer);
            throw;
        }
    }

    /// <summary>将请求写入指定缓冲区。生成模型直接编码请求头快照，外部实现取得独立的请求头对象。</summary>
    internal static void WriteRequest(IUaServiceRequest request, in UaRequestHeaderSnapshot requestHeader,
        IBufferWriter<byte> output, UaEncodingLimits? limits = null)
    {
        var writer = new UaBinaryWriter(output, limits);
        writer.WriteNodeId(new UaNodeId(request.BinaryEncodingId));
        if (request is IUaBinaryRequest binary)
            binary.Encode(ref writer, in requestHeader);
        else
            request.Encode(ref writer, requestHeader.ToModel());
    }

    /// <summary>
    /// 将已知模型编码为 ExtensionObject 正文，保持类型标识与数据类型标识分离。
    /// </summary>
    public static UaExtensionObject EncodeExtension(IUaEncodable value, UaEncodingLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(value);
        var buffer = RentEncodingBuffer();
        try
        {
            var writer = new UaBinaryWriter(buffer, limits);
            value.Encode(ref writer);
            return new UaExtensionObject(new UaNodeId(value.BinaryEncodingId), (byte)UaExtensionObjectEncodings.Binary, buffer.Span.ToArray());
        }
        finally
        {
            ReturnEncodingBuffer(buffer);
        }
    }

    /// <summary>
    /// 复制已完成编码的历史正文；各段拥有独立数组，公开Body仅在实际访问时合并为连续快照。
    /// </summary>
    internal static UaExtensionObject CopyExtensionBody(uint binaryEncodingId, ReadOnlySpan<byte> body)
    {
        var id = new UaNodeId(binaryEncodingId);
        if (body.Length <= OwnedBodySegmentLength)
            return new UaExtensionObject(id, (byte)UaExtensionObjectEncodings.Binary, body.ToArray());
        var first = new UaMessageSegment(body[..OwnedBodySegmentLength].ToArray(), 0);
        var last = first;
        for (var offset = OwnedBodySegmentLength; offset < body.Length; offset += OwnedBodySegmentLength)
            last = last.Append(body.Slice(offset, Math.Min(OwnedBodySegmentLength, body.Length - offset)).ToArray());
        return UaExtensionObject.FromOwnedBody(id, (byte)UaExtensionObjectEncodings.Binary,
            new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length));
    }

    /// <summary>
    /// 每次编码独占一个可增长租赁缓冲，调用方必须在同步编码或内部发送完成后释放，不向外部交付借用正文。
    /// </summary>
    internal static ByteBlock CreateBuffer() => new(InitialBufferCapacity, RentBuffer, ReturnBuffer);

    /// <summary>
    /// 正文编码租出缓存或创建新缓冲，直到同步复制或异步发送完成前都由调用方独占。
    /// </summary>
    internal static ByteBlock RentEncodingBuffer() => Interlocked.Exchange(ref _cachedBuffer, null) ?? CreateBuffer();

    /// <summary>
    /// 每份正文租约仅归还一次；清空全部容量后最多缓存一个小缓冲，扩容缓冲及竞争落选者直接释放。
    /// </summary>
    internal static void ReturnEncodingBuffer(ByteBlock? buffer)
    {
        if (buffer == null) return;
        if (buffer.Capacity == InitialBufferCapacity)
        {
            buffer.Clear();
            buffer.Reset();
            if (Interlocked.CompareExchange(ref _cachedBuffer, buffer, null) == null) return;
        }
        buffer.Dispose();
    }

    /// <summary>
    /// 临时正文由本次编码或内部发送独占，公共编码接口仍复制为调用方独占的数组。
    /// </summary>
    private static Memory<byte> RentBuffer(int capacity) => ArrayPool<byte>.Shared.Rent(capacity);

    /// <summary>
    /// 扩容替换和最终释放均清空整个租赁数组，避免正文或凭据残留在共享池中。
    /// </summary>
    private static void ReturnBuffer(Memory<byte> memory)
    {
        if (MemoryMarshal.TryGetArray((ReadOnlyMemory<byte>)memory, out var buffer))
            ArrayPool<byte>.Shared.Return(buffer.Array!, clearArray: true);
    }

    /// <summary>
    /// 静态注册表分别识别已知 Binary 和 XML 编码节点；未知正文保留原 ExtensionObject，不臆造 CLR 类型。
    /// </summary>
    public static IUaEncodable? DecodeExtension(UaExtensionObject value, UaEncodingLimits? limits = null, UaTextEncodingContext? context = null)
    {
        if (value.EncodingId.Kind != 0 || value.EncodingId.NamespaceIndex != 0)
            return null;
        if (value.Encoding == UaExtensionObjectEncodings.Binary && value.EncodingId.NumericIdentifier == UaBinaryEncodingIds.HistoryData
            && value.DeferredBody is { } bodyOwner && bodyOwner.TryGetPrivateArray(out var privateBytes)
            && UaIndexedHistoryValues.CanIndex(privateBytes.Span))
            return new HistoryData { DataValues = UaIndexedHistoryValues.Read(privateBytes, limits, bodyOwner.TextCache) };
        if (value.Encoding == UaExtensionObjectEncodings.Binary
            && value.EncodingId.NumericIdentifier == UaBinaryEncodingIds.HistoryModifiedData
            && (limits == null || ReferenceEquals(limits, UaEncodingLimits.Default))
            && value.DeferredBody?.History is { } history)
            return history.Decode(value.DeferredBody.TextCache);
        if (value.Encoding == UaExtensionObjectEncodings.Binary && value.DeferredBody?.Sparse is { } sparse)
        {
            if (sparse.Length > (limits ?? UaEncodingLimits.Default).MaxMessageLength)
                throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "UA message exceeds the decoding limit.");
            var scratch = UaChunkReassembler.RentBody(sparse.Length);
            try
            {
                var bodyBytes = scratch.AsMemory(0, sparse.Length);
                sparse.CopyTo(bodyBytes.Span);
                var source = new UaBinaryReader(bodyBytes, limits, false, responseTextCache: value.DeferredBody.TextCache);
                var decoded = UaProtocolCodec.Decode(value.EncodingId.NumericIdentifier, ref source);
                if (decoded != null) source.EnsureEnd();
                return decoded;
            }
            finally
            {
                UaChunkReassembler.ReturnBody(scratch);
            }
        }
        if (value.Encoding == UaExtensionObjectEncodings.Binary && value.DeferredBody is { } deferred && deferred.TryGetSequence(out var sequence))
        {
            var segmented = new UaBinaryReader(sequence, limits, responseTextCache: deferred.TextCache);
            var decoded = UaProtocolCodec.Decode(value.EncodingId.NumericIdentifier, ref segmented);
            if (decoded != null) segmented.EnsureEnd();
            return decoded;
        }
        if (value.EncodedBody is not { } body) return null;
        if (value.Encoding == UaExtensionObjectEncodings.Xml)
        {
            using var xmlReader = new UaXmlReader(body, context, limits);
            var xmlValue = UaXmlProtocolCodec.ReadExtensionBody(xmlReader, value.EncodingId.NumericIdentifier);
            if (xmlValue != null) xmlReader.EnsureEnd();
            return xmlValue;
        }
        if (value.Encoding != UaExtensionObjectEncodings.Binary) return null;
        var reader = new UaBinaryReader(body, limits, false, responseTextCache: value.DeferredBody?.TextCache);
        var result = UaProtocolCodec.Decode(value.EncodingId.NumericIdentifier, ref reader);
        if (result != null)
            reader.EnsureEnd();
        return result;
    }
}
