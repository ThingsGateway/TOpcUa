using System;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.QuickStart;

/// <summary>用可控业务完成信号演示变量异步写入、等待期间读取以及失败保留原值。</summary>
internal static class SampleAsyncValueWrite
{
    /// <summary>示例变量使用应用字符串身份，协议属性和状态采用标准常量。</summary>
    private static readonly UaNodeId SetpointId = new("AsyncSetpoint", 1);

    /// <summary>模拟外部设备完成响应，在响应前通过同一客户端读取尚未变更的节点值。</summary>
    internal static async Task RunAsync(string endpoint, CancellationToken cancellationToken)
    {
        var entered = new TaskCompletionSource<UaValueWriteContext>(TaskCreationOptions.RunContinuationsAsynchronously);
        var completion = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new UaServer("urn:example:async-write:server");
        var node = new UaNode(SetpointId, NodeClass.Variable, new(1, "AsyncSetpoint"), new("异步设定值"),
            UaNodeIds.Int32, new(UaVariant.FromInt32(10)), writable: true,
            options: new UaNodeOptions
            {
                ValueWriterAsync = async (context, token) =>
                {
                    if (context.Value.Value!.Value.GetInt32() < 0) return UaStatusCodes.BadOutOfRange;
                    entered.TrySetResult(context);
                    return await completion.Task.WaitAsync(token).ConfigureAwait(false);
                }
            });
        server.AddressSpace.AddNode(node);
        server.AddressSpace.AddReference(UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, SetpointId);
        await server.StartAsync(endpoint, cancellationToken);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, cancellationToken);
        await client.OpenSessionAsync(cancellationToken);
        var pending = client.WriteAsync(Request(42), cancellationToken).AsTask();
        try
        {
            var context = await entered.Task.WaitAsync(cancellationToken);
            if (context.NodeId != SetpointId || context.User == null || pending.IsCompleted || await ReadAsync(client, cancellationToken) != 10)
                throw new InvalidOperationException("The pending business write changed the stored value.");
            completion.SetResult(UaStatusCodes.Good);
            var accepted = await pending;
            if (accepted.Results is not [UaStatusCodes.Good] || await ReadAsync(client, cancellationToken) != 42)
                throw new InvalidOperationException("The completed business write did not publish the value.");
            var rejected = await client.WriteAsync(Request(-1), cancellationToken);
            if (rejected.Results is not [UaStatusCodes.BadOutOfRange] || await ReadAsync(client, cancellationToken) != 42)
                throw new InvalidOperationException("The rejected business write changed the stored value.");
            Console.WriteLine("PASS: asynchronous variable write, concurrent read and rejected value completed.");
        }
        finally
        {
            completion.TrySetResult(UaStatusCodes.BadRequestCancelledByClient);
            try { await pending; }
            catch (Exception) when (cancellationToken.IsCancellationRequested) { }
        }
    }

    /// <summary>每次使用独立请求值，客户端保留各请求自己的关联和结果。</summary>
    private static WriteRequest Request(int value) => new()
    {
        NodesToWrite = new[] { new WriteValue { NodeId = SetpointId, AttributeId = UaAttributeIds.Value,
            Value = new(UaVariant.FromInt32(value)) } }
    };

    /// <summary>通过真实Read结果观察服务器缓存，品质失败不能当作正常旧值。</summary>
    private static async Task<int> ReadAsync(UaClient client, CancellationToken cancellationToken)
    {
        var response = await client.ReadAsync(new ReadRequest
        {
            NodesToRead = new[] {
            new ReadValueId { NodeId = SetpointId, AttributeId = UaAttributeIds.Value } }
        }, cancellationToken);
        if (response.Results is not [{ StatusCode: UaStatusCodes.Good }])
            throw new InvalidOperationException("The asynchronous variable could not be read.");
        return response.Results[0].Value!.Value.GetInt32();
    }
}
