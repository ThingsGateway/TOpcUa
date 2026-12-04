using System;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.QuickStart;

/// <summary>
/// 向显式 LDS 注册独立服务器，执行真实业务读，自动续租并在退出前检查离线确认。
/// </summary>
internal static class SampleDiscoveryRegistration
{
    /// <summary>
    /// 有限宿主时间供示例观察多次续租，LDS 不可达或注销失败均返回调用方错误。
    /// </summary>
    internal static async Task RunAsync(string endpoint, string discoveryEndpoint, CancellationToken cancellationToken)
    {
        await using var server = new UaServer(SampleModel.ApplicationUri)
        {
            DiscoveryRegistration = new UaDiscoveryRegistrationOptions
            {
                EndpointUrl = discoveryEndpoint,
                RegistrationInterval = 1000,
                InitialRetryDelay = 250,
                MaximumRetryDelay = 1000,
                OperationTimeout = 2000,
                ServerNames = new[] { new UaLocalizedText("TGateway independent sample", "en-US") },
                MdnsServerName = "TGateway.OpcUa.Sample",
                ServerCapabilities = new[] { "DA" }
            }
        };
        SampleModel.Install(server);
        await server.StartAsync(endpoint, cancellationToken);
        await using (var client = new UaClient())
        {
            await client.ConnectAsync(endpoint, cancellationToken);
            await client.OpenSessionAsync(cancellationToken);
            var read = await client.ReadAsync(new ReadRequest
            {
                NodesToRead = new[] { new ReadValueId { NodeId = UaNodeIds.ServerStatusState, AttributeId = UaAttributeIds.Value } },
                TimestampsToReturn = TimestampsToReturn.Neither
            }, cancellationToken);
            if (read.Results is not { Length: 1 } || read.Results[0].StatusCode != UaStatusCodes.Good
                || read.Results[0].Value!.Value.GetInt32() != (int)ServerState.Running)
                throw new InvalidOperationException("The registered business endpoint did not return its running state.");
        }
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lifetime.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, lifetime.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
        }
        await server.DisposeAsync();
        var status = server.DiscoveryRegistrationStatus!;
        if (!status.IsStopped || !status.UnregistrationAttempted || status.RegistrationMayExist || status.LastConfirmedOnline
            || status.RegistrationAttempts < 2 || status.LastRegistrationTime == null || status.LastServiceResult != UaStatusCodes.Good
            || status.LastError != null)
            throw new InvalidOperationException($"Discovery registration did not complete online, renewal and offline confirmation: {status}.");
        Console.WriteLine($"PASS: registered, renewed and unregistered the actual endpoint; attempts={status.RegistrationAttempts}, legacy={status.UsesLegacyService}.");
    }
}
