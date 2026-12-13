using System;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.InteropIndependent;

/// <summary>核对冻结官方Server的查询服务边界，准确不支持不能冒充查询引擎已经实现。</summary>
internal static class QueryServiceVerification
{
    /// <summary>两种查询与游标释放都必须准确拒绝，每次拒绝后立即验证同一Session仍能读取原业务值。</summary>
    internal static async Task VerifyAsync(UaClient client, UaNodeId setpoint, CancellationToken cancellationToken)
    {
        await UnsupportedAsync(async () => (await client.QueryFirstAsync(new()
        {
            MaxDataSetsToReturn = 1,
            MaxReferencesToReturn = 1,
            NodeTypes = new[] { new NodeTypeDescription {
                TypeDefinitionNode = new UaExpandedNodeId(UaNodeIds.BaseObjectType), IncludeSubTypes = true,
                DataToReturn = new[] { new QueryDataDescription { AttributeId = UaAttributeIds.NodeId, RelativePath = new RelativePath() } } } }
        }, cancellationToken)).ResponseHeader.ServiceResult);
        await RequireValueAsync(client, setpoint, cancellationToken);
        foreach (var release in new[] { false, true })
        {
            await UnsupportedAsync(async () => (await client.QueryNextAsync(new()
            {
                ReleaseContinuationPoint = release,
                ContinuationPoint = "unknown-query-cursor"u8.ToArray()
            }, cancellationToken)).ResponseHeader.ServiceResult);
            await RequireValueAsync(client, setpoint, cancellationToken);
        }
        Console.WriteLine("QueryServiceVerification: independent client; QueryFirst, QueryNext and cursor release returned BadServiceUnsupported; same-session reads preserved Double 44.5.");
    }

    /// <summary>仅准确服务状态可以满足拒绝要求，传输错误、取消及其它异常必须保留为失败。</summary>
    private static async Task UnsupportedAsync(Func<Task<uint>> operation)
    {
        uint status;
        try { status = await operation(); }
        catch (UaException error) { status = error.StatusCode; }
        if (status != UaStatusCodes.BadServiceUnsupported)
            throw new InvalidOperationException($"The official query service returned {status} instead of BadServiceUnsupported.");
    }

    /// <summary>准确业务值排除查询拒绝实际破坏会话或通道的假通过。</summary>
    private static async Task RequireValueAsync(UaClient client, UaNodeId node, CancellationToken cancellationToken)
    {
        var read = await client.ReadAsync(new()
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { new ReadValueId { NodeId = node, AttributeId = UaAttributeIds.Value } }
        }, cancellationToken);
        if (read.ResponseHeader.ServiceResult != UaStatusCodes.Good || read.Results is not { Length: 1 }
            || read.Results[0].StatusCode != UaStatusCodes.Good || read.Results[0].Value is not { Type: UaBuiltInType.Double, IsArray: false } value
            || value.Value is not double actual || actual != 44.5)
            throw new InvalidOperationException("The official query refusal did not preserve the same-session business value.");
    }
}
