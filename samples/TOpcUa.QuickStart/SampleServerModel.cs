using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.QuickStart;

/// <summary>通过独立TCP客户端浏览标准服务器模型，读取真实构建信息、状态和能力，并订阅动态UTC时间。</summary>
internal static class SampleServerModel
{
    /// <summary>配置、状态、协议读取和停止使用公开入口；时钟显示只保留最新样本，结束时释放监听、会话和订阅。</summary>
    internal static async Task RunAsync(string endpoint, CancellationToken cancellationToken)
    {
        await using var server = new UaServer("urn:example:server-model")
        {
            MaximumSessions = 8,
            Information = new()
            {
                ProductUri = "urn:example:standalone-product",
                ProductName = "Independent OPC UA Server",
                ManufacturerName = "Example",
                SoftwareVersion = "1.0.0",
                BuildNumber = "example",
                BuildDate = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)
            }
        };
        if (server.ServerStatus.State != ServerState.Shutdown || server.ServerStatus.ServiceLevel != 0)
            throw new InvalidOperationException("A server without a listener must not advertise a running service.");
        await server.StartAsync(endpoint, cancellationToken);
        await using var client = new UaClient(); await client.ConnectAsync(endpoint, cancellationToken); await client.OpenSessionAsync(cancellationToken);
        var path = await client.TranslateBrowsePathsToNodeIdsAsync(new TranslateBrowsePathsToNodeIdsRequest
        {
            BrowsePaths = new[] {
            new BrowsePath { StartingNode = UaNodeIds.Server, RelativePath = new() { Elements = new[] { "ServerStatus", "BuildInfo", "ProductName" }
                .Select(name => new RelativePathElement { ReferenceTypeId = UaNodeIds.HasComponent, TargetName = new(0, name) }).ToArray() } } }
        }, cancellationToken);
        if (path.Results is not [{ StatusCode: UaStatusCodes.Good, Targets: [{ RemainingPathIndex: uint.MaxValue }] }]
            || path.Results[0].Targets![0].TargetId.NodeId != UaNodeIds.ServerStatusBuildInfoProductName)
            throw new InvalidOperationException("The standard server model browse path did not resolve completely.");
        var read = await client.ReadAsync(new ReadRequest
        {
            NodesToRead = new[] {
            UaNodeIds.ServerStatus, UaNodeIds.ServerStatusBuildInfoProductName, UaNodeIds.ServerCapabilitiesMaxSessions,
            UaNodeIds.ServerServiceLevel }.Select(id => new ReadValueId { NodeId = id, AttributeId = UaAttributeIds.Value }).ToArray()
        }, cancellationToken);
        if (read.Results == null || read.Results.Length != 4 || read.Results.Any(item => item.StatusCode != UaStatusCodes.Good))
            throw new InvalidOperationException("The standard server model read failed.");
        var status = (ServerStatusDataType)UaMessageEncoding.DecodeExtension((UaExtensionObject)read.Results[0].Value!.Value.Value!)!;
        if (status.State != ServerState.Running || status.StartTime != server.ServerStatus.StartTime
            || status.BuildInfo.ProductUri != server.Information.ProductUri || status.BuildInfo.BuildDate != server.Information.BuildDate
            || (string?)read.Results[1].Value!.Value.Value != server.Information.ProductName
            || read.Results[2].Value!.Value.GetUInt32() != server.MaximumSessions || read.Results[3].Value!.Value.GetByte() != byte.MaxValue)
            throw new InvalidOperationException("The standard server model did not reflect its actual instance configuration and lifecycle.");
        var subscription = await client.CreateSubscriptionAsync(new CreateSubscriptionRequest
        {
            RequestedPublishingInterval = 100,
            RequestedMaxKeepAliveCount = 10,
            RequestedLifetimeCount = 100,
            PublishingEnabled = true
        }, cancellationToken);
        var created = await client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
        {
            SubscriptionId = subscription.SubscriptionId,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest { ItemToMonitor = new() { NodeId = UaNodeIds.ServerStatusCurrentTime,
                AttributeId = UaAttributeIds.Value }, MonitoringMode = MonitoringMode.Reporting,
                RequestedParameters = new() { ClientHandle = 1, SamplingInterval = 100, QueueSize = 1, DiscardOldest = true } } }
        }, cancellationToken);
        if (created.Results is not [{ StatusCode: UaStatusCodes.Good }])
            throw new InvalidOperationException("The dynamic server time monitored item was not created.");
        var published = await client.PublishAsync(new PublishRequest(), cancellationToken);
        var change = (DataChangeNotification)UaMessageEncoding.DecodeExtension(published.NotificationMessage.NotificationData!.Single())!;
        var notifications = change.MonitoredItems ?? Array.Empty<MonitoredItemNotification>();
        if (notifications.Length == 0 || notifications.Any(item => item.ClientHandle != 1
            || item.Value.StatusCode != UaStatusCodes.Good || item.Value.Value?.Type != UaBuiltInType.DateTime))
            throw new InvalidOperationException("The dynamic server time notification did not match its contract: "
                + string.Join(", ", notifications.Select(item => $"handle={item.ClientHandle}; status={item.Value.StatusCode:X8}; type={item.Value.Value?.Type}")));
        var written = await client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[] { new WriteValue { NodeId = UaNodeIds.ServerStatusState,
            AttributeId = UaAttributeIds.Value, Value = new(UaVariant.FromInt32((int)ServerState.Shutdown)) } }
        }, cancellationToken);
        if (written.Results is not [UaStatusCodes.BadNotWritable])
            throw new InvalidOperationException("A remote caller changed the read-only server state.");
        await client.CloseSessionAsync(new CloseSessionRequest { DeleteSubscriptions = true }, cancellationToken);
        await server.DisposeAsync();
        if (server.ServerStatus.State != ServerState.Shutdown || server.ServerStatus.ServiceLevel != 0)
            throw new InvalidOperationException("The stopped server retained its running state.");
        Console.WriteLine("PASS: standard server browse, status, build information, actual capacity, dynamic time, read-only state and shutdown.");
    }
}
