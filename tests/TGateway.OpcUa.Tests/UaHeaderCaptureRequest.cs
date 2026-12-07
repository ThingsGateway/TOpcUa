using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>外部请求保留传入头并按标准GetEndpoints线格式发送，以验证公开扩展编码边界。</summary>
internal sealed class UaHeaderCaptureRequest : IUaServiceRequest
{
    /// <summary>调用方原始头不会被客户端替换或写入关联状态。</summary>
    public RequestHeader RequestHeader { get; set; } = new();

    /// <summary>保留本次调用传入的独占头，后继调用不得覆盖它。</summary>
    internal RequestHeader? CapturedHeader { get; private set; }

    /// <summary>使用标准发现服务身份，让真实对端能够独立解码。</summary>
    public uint BinaryEncodingId => UaBinaryEncodingIds.GetEndpointsRequest;

    /// <summary>无头覆盖时仍使用调用方原头。</summary>
    public void Encode(ref UaBinaryWriter writer) => Encode(ref writer, RequestHeader);

    /// <summary>仅捕获公开入口实际收到的头，不借用客户端内部状态。</summary>
    public void Encode(ref UaBinaryWriter writer, RequestHeader requestHeader)
    {
        CapturedHeader = requestHeader;
        UaProtocolCodec.WriteGetEndpointsRequest(ref writer, new GetEndpointsRequest { EndpointUrl = "custom" }, requestHeader);
    }
}
