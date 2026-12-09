using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>单节点修改历史请求的测试响应投影，业务正文由正式生成读取器直接创建。</summary>
internal sealed class DirectHistoryResponse : HistoryReadResponse
{
    /// <summary>接收回调生成的独立历史值，测试保留到连接关闭之后验证所有权。</summary>
    internal HistoryModifiedData Data { get; private set; } = null!;

    /// <summary>按标准历史响应外壳读取唯一节点，内层扩展直接交给源生成解码器。</summary>
    internal static DirectHistoryResponse Read(ref UaBinaryReader reader)
    {
        reader.EnterStructure();
        try
        {
            var response = new DirectHistoryResponse { ResponseHeader = UaProtocolCodec.ReadResponseHeader(ref reader) };
            if (reader.ReadArrayLength() != 1)
                throw new UaException(UaStatusCodes.BadDecodingError, "The response must contain one history node.");
            reader.EnterStructure();
            try
            {
                var status = reader.ReadUInt32();
                var continuation = reader.ReadByteString();
                response.Data = reader.ReadExtensionObject(new UaNodeId(UaBinaryEncodingIds.HistoryModifiedData),
                    UaProtocolCodec.ReadHistoryModifiedData);
                response.Results = new[] { new HistoryReadResult { StatusCode = status, ContinuationPoint = continuation,
                    HistoryData = UaExtensionObject.FromModel(response.Data) } };
            }
            finally
            {
                reader.ExitStructure();
            }
            if (reader.ReadArrayLength() > 0)
                throw new UaException(UaStatusCodes.BadDecodingError, "The fixture did not request operation diagnostics.");
            return response;
        }
        finally
        {
            reader.ExitStructure();
        }
    }
}
