using System;
using System.Threading;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>公开请求扩展记录真实编码次数和所需正文大小，用于验证准入先于编码与大缓冲扩容。</summary>
internal sealed class UaObservedEncodingRequest : IUaServiceRequest
{
    /// <summary>调用方头由客户端复制，测试不通过读取生产内部字段推断准入。</summary>
    public RequestHeader RequestHeader { get; set; } = new();

    /// <summary>使用标准发现请求编号，实际发出的请求由真实TCP对端解码。</summary>
    public uint BinaryEncodingId => EncodingId;

    /// <summary>可改成控制请求编号，验证类型身份检查不会仅凭外部编码编号授予控制额度。</summary>
    internal uint EncodingId { get; init; } = UaBinaryEncodingIds.GetEndpointsRequest;

    /// <summary>外部请求调用公开编码器时唯一增加，用于证明被拒请求是否已开始编码。</summary>
    private int _encodingCalls;

    /// <summary>可观察的实际编码调用数，测试并行读取时使用同一内存可见性约定。</summary>
    internal int EncodingCalls => Volatile.Read(ref _encodingCalls);

    /// <summary>用单个大字段要求扩容；测试在创建请求前已准备该数组，不将输入成本计为客户端分配。</summary>
    internal byte[]? Body { get; init; }

    /// <summary>可选原始编码错误，用于检查失败后数量和正文资格都已归还。</summary>
    internal Exception? Failure { get; init; }

    /// <summary>正文完成后再申请零长度写入，验证精确预算不会把空字段计作额外字节。</summary>
    internal bool AppendEmptyWrite { get; init; }

    /// <summary>没有覆盖头时仍通过同一编码方法执行。</summary>
    public void Encode(ref UaBinaryWriter writer) => Encode(ref writer, RequestHeader);

    /// <summary>先写入真实请求头，再请求大字段区域或发出标准GetEndpoints正文。</summary>
    public void Encode(ref UaBinaryWriter writer, RequestHeader requestHeader)
    {
        Interlocked.Increment(ref _encodingCalls);
        if (Failure != null) throw Failure;
        if (Body != null)
        {
            UaProtocolCodec.WriteRequestHeader(ref writer, requestHeader);
            writer.WriteByteString(Body);
            return;
        }
        UaProtocolCodec.WriteGetEndpointsRequest(ref writer, new GetEndpointsRequest { EndpointUrl = "observed-request" }, requestHeader);
        if (AppendEmptyWrite) writer.WriteRaw(ReadOnlySpan<byte>.Empty);
    }
}
