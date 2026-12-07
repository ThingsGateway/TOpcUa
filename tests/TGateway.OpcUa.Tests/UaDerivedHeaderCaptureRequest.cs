using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>标准模型派生类重新实现公开请求编码，用于确认内部快路径尊重既有接口分派。</summary>
internal sealed class UaDerivedHeaderCaptureRequest : GetEndpointsRequest, IUaServiceRequest
{
    /// <summary>记录派生编码入口收到的独占头，调用方可在返回后继续观察。</summary>
    internal RequestHeader? CapturedHeader { get; private set; }

    /// <summary>派生类显式编码入口须在网络发送时生效，不能被标准模型快路径越过。</summary>
    void IUaServiceRequest.Encode(ref UaBinaryWriter writer, RequestHeader requestHeader)
    {
        CapturedHeader = requestHeader;
        UaProtocolCodec.WriteGetEndpointsRequest(ref writer, new GetEndpointsRequest { EndpointUrl = "derived" }, requestHeader);
    }
}
