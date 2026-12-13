using System;
using System.Threading;
using System.Threading.Tasks;

namespace TOpcUa.InteropReference;

/// <summary>官方Client核对新Server无查询引擎时的准确标准拒绝和拒绝后的会话可用性。</summary>
internal static class OfficialQueryServiceVerification
{
    /// <summary>每个请求保留五秒服务期限，所有服务还受调用方的总取消预算约束。</summary>
    private const uint ServiceTimeoutMilliseconds = 5000;

    /// <summary>查询首次、后继及释放均经官方原生协议发送，失败后读取原值并核对真实能力声明。</summary>
    internal static async Task VerifyAsync(ITransportChannel channel, NodeId token, NodeId setpoint, CancellationToken cancellationToken)
    {
        uint handle = 0;
        var capability = (ReadResponse)await channel.SendRequestAsync(new ReadRequest
        {
            RequestHeader = Header(token, ++handle),
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { new ReadValueId {
                NodeId = VariableIds.Server_ServerCapabilities_MaxQueryContinuationPoints, AttributeId = Attributes.Value } }
        }, cancellationToken);
        if (capability.ResponseHeader.ServiceResult != StatusCodes.Good || capability.Results.Count != 1
            || capability.Results[0].StatusCode != StatusCodes.Good || !capability.Results[0].WrappedValue.Equals(Variant.From((ushort)0)))
            throw new InvalidOperationException("The independent server advertised query continuation capacity without a query engine.");
        await UnsupportedAsync(channel, new QueryFirstRequest
        {
            RequestHeader = Header(token, ++handle),
            MaxDataSetsToReturn = 1,
            MaxReferencesToReturn = 1,
            NodeTypes = new[] { new NodeTypeDescription {
                TypeDefinitionNode = ObjectTypeIds.BaseObjectType, IncludeSubTypes = true,
                DataToReturn = new[] { new QueryDataDescription { AttributeId = Attributes.NodeId, RelativePath = new RelativePath() } } } }
        }, cancellationToken);
        await RequireValueAsync(channel, token, setpoint, ++handle, cancellationToken);
        foreach (var release in new[] { false, true })
        {
            await UnsupportedAsync(channel, new QueryNextRequest
            {
                RequestHeader = Header(token, ++handle),
                ReleaseContinuationPoint = release,
                ContinuationPoint = ByteString.Create("unknown-query-cursor"u8)
            }, cancellationToken);
            await RequireValueAsync(channel, token, setpoint, ++handle, cancellationToken);
        }
        Console.WriteLine("QueryServiceVerification: official client; QueryFirst, QueryNext and cursor release returned BadServiceUnsupported; same-session reads preserved Double 44.5.");
    }

    /// <summary>官方通道抛出的服务异常与显式故障响应按相同精确状态判断，取消或连接错误不计为正确拒绝。</summary>
    private static async Task UnsupportedAsync(ITransportChannel channel, IServiceRequest request, CancellationToken cancellationToken)
    {
        StatusCode status;
        try { status = (await channel.SendRequestAsync(request, cancellationToken)).ResponseHeader.ServiceResult; }
        catch (ServiceResultException error) { status = error.StatusCode; }
        if (status != StatusCodes.BadServiceUnsupported)
            throw new InvalidOperationException($"The independent query service returned {status} instead of BadServiceUnsupported.");
    }

    /// <summary>拒绝后相同认证令牌必须仍能读取准确Double，不能用新建会话掩盖查询破坏连接。</summary>
    private static async Task RequireValueAsync(ITransportChannel channel, NodeId token, NodeId node, uint handle, CancellationToken cancellationToken)
    {
        var read = (ReadResponse)await channel.SendRequestAsync(new ReadRequest
        {
            RequestHeader = Header(token, handle),
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { new ReadValueId { NodeId = node, AttributeId = Attributes.Value } }
        }, cancellationToken);
        if (read.ResponseHeader.ServiceResult != StatusCodes.Good || read.Results.Count != 1 || read.Results[0].StatusCode != StatusCodes.Good
            || !read.Results[0].WrappedValue.Equals(Variant.From(44.5)))
            throw new InvalidOperationException("The independent query refusal did not preserve the same-session business value.");
    }

    /// <summary>真实请求头绑定原Session并提供明确时间及关联身份。</summary>
    private static RequestHeader Header(NodeId token, uint handle) => new()
    {
        AuthenticationToken = token,
        RequestHandle = handle,
        Timestamp = DateTimeUtc.Now,
        TimeoutHint = ServiceTimeoutMilliseconds
    };
}
