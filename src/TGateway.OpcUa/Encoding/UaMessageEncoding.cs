using System;
using System.Buffers;
using System.Runtime.InteropServices;

using TGateway.OpcUa.Protocol;

using TouchSocket.Core;

namespace TGateway.OpcUa;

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
    /// 编码类型编号及正文，返回自有数组用于跨异步传输。
    /// </summary>
    public static byte[] EncodeMessage(IUaEncodable value, UaEncodingLimits? limits = null)
    {
        using var buffer = EncodeMessageBuffer(value, limits);
        return buffer.Span.ToArray();
    }

    /// <summary>
    /// 将类型编号和正文完整写入独占缓冲，失败时清空归还，成功时由内部发送者在消费结束后释放。
    /// </summary>
    internal static ByteBlock EncodeMessageBuffer(IUaEncodable value, UaEncodingLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(value);
        var buffer = CreateBuffer();
        try
        {
            var writer = new UaBinaryWriter(buffer, limits);
            writer.WriteNodeId(new UaNodeId(value.BinaryEncodingId));
            value.Encode(ref writer);
            return buffer;
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 使用本次调用独占的头编码标准请求，不回写调用方的共享请求对象。
    /// </summary>
    public static byte[] EncodeRequest(IUaServiceRequest request, RequestHeader requestHeader, UaEncodingLimits? limits = null)
    {
        using var buffer = EncodeRequestBuffer(request, requestHeader, limits);
        return buffer.Span.ToArray();
    }

    /// <summary>
    /// 完整编码后转移独占缓冲给内部发送者，失败时清空归还，成功时必须在最后一次消费后释放。
    /// </summary>
    internal static ByteBlock EncodeRequestBuffer(IUaServiceRequest request, RequestHeader requestHeader, UaEncodingLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(requestHeader);
        var buffer = CreateBuffer();
        try
        {
            var writer = new UaBinaryWriter(buffer, limits);
            writer.WriteNodeId(new UaNodeId(request.BinaryEncodingId));
            request.Encode(ref writer, requestHeader);
            return buffer;
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 将已知模型编码为 ExtensionObject 正文，保持类型标识与数据类型标识分离。
    /// </summary>
    public static UaExtensionObject EncodeExtension(IUaEncodable value, UaEncodingLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(value);
        using var buffer = CreateBuffer();
        var writer = new UaBinaryWriter(buffer, limits);
        value.Encode(ref writer);
        return new UaExtensionObject(new UaNodeId(value.BinaryEncodingId), (byte)UaExtensionObjectEncodings.Binary, buffer.Span.ToArray());
    }

    /// <summary>
    /// 每次编码独占一个可增长租赁缓冲，调用方必须在同步编码或内部发送完成后释放，不向外部交付借用正文。
    /// </summary>
    internal static ByteBlock CreateBuffer() => new(InitialBufferCapacity, RentBuffer, ReturnBuffer);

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
        if (value.EncodingId.Kind != 0 || value.EncodingId.NamespaceIndex != 0 || value.Body == null)
            return null;
        if (value.Encoding == UaExtensionObjectEncodings.Xml)
        {
            using var xmlReader = new UaXmlReader(value.Body, context, limits);
            var xmlValue = UaXmlProtocolCodec.ReadExtensionBody(xmlReader, value.EncodingId.NumericIdentifier);
            if (xmlValue != null) xmlReader.EnsureEnd();
            return xmlValue;
        }
        if (value.Encoding != UaExtensionObjectEncodings.Binary) return null;
        var reader = new UaBinaryReader(value.Body, limits);
        var result = UaProtocolCodec.Decode(value.EncodingId.NumericIdentifier, ref reader);
        if (result != null)
            reader.EnsureEnd();
        return result;
    }
}
