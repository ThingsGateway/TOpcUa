using System;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.QuickStart;

/// <summary>
/// 展示服务器主动拨号、客户端反向监听、真实会话及断线后的同Session恢复。
/// </summary>
internal static class SampleReverseConnect
{
    /// <summary>
    /// 持续目标维护实际反向通道，客户端每次显式接纳并选择创建或恢复会话，结束时各自释放拥有的资源。
    /// </summary>
    internal static async Task RunAsync(string serverEndpoint, string listenerEndpoint, CancellationToken cancellationToken)
    {
        await using var server = new UaServer(SampleModel.ApplicationUri);
        SampleModel.Install(server);
        await server.StartAsync(serverEndpoint, cancellationToken);
        await using var listener = new UaReverseConnectListener();
        await listener.StartAsync(listenerEndpoint, cancellationToken);
        await using var first = new UaClient();
        var accepting = first.ConnectReverseAsync(listener, serverEndpoint, SampleModel.ApplicationUri, cancellationToken).AsTask();
        await using var target = server.AddReverseConnection(new UaReverseConnectOptions
        {
            ListenerUrl = listenerEndpoint,
            ReconnectInterval = 100,
            InitialRetryDelay = 100,
            MaximumRetryDelay = 1000
        });
        await accepting;
        await first.OpenSessionAsync(cancellationToken);
        var token = first.AuthenticationToken;
        var write = await first.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[] { new WriteValue
        {
            NodeId = SampleModel.SetpointId, AttributeId = UaAttributeIds.Value, Value = new UaDataValue(UaVariant.FromDouble(47.5))
        } }
        }, cancellationToken);
        if (write.Results is not { Length: 1 } || write.Results[0] != UaStatusCodes.Good)
            throw new InvalidOperationException("The reverse client could not write Setpoint.");
        using var recovery = first.CaptureSessionRecovery();
        await first.DisposeAsync();
        await using var next = new UaClient();
        await next.ConnectReverseAsync(listener, serverEndpoint, SampleModel.ApplicationUri, cancellationToken);
        await next.RecoverSessionAsync(recovery, cancellationToken);
        var read = await next.ReadAsync(new ReadRequest
        {
            NodesToRead = new[] { new ReadValueId
        { NodeId = SampleModel.SetpointId, AttributeId = UaAttributeIds.Value } }
        }, cancellationToken);
        if (next.AuthenticationToken != token || read.Results is not { Length: 1 } || read.Results[0].StatusCode != UaStatusCodes.Good
            || read.Results[0].Value?.Type != UaBuiltInType.Double || read.Results[0].Value!.Value.GetDouble() != 47.5)
            throw new InvalidOperationException("The reverse reconnect did not preserve the original session and exact Setpoint.");
        await next.CloseSessionAsync(new CloseSessionRequest { DeleteSubscriptions = true }, cancellationToken);
        await target.DisposeAsync();
        if (!target.Status.IsStopped || target.Status.IsConnected || target.Status.ConnectionAttempts < 2)
            throw new InvalidOperationException("The reverse target did not finish its owned reconnect lifecycle.");
        Console.WriteLine("PASS: reverse TCP preserved the server/client roles, Setpoint 47.5 and the original session after reconnect.");
    }
}
