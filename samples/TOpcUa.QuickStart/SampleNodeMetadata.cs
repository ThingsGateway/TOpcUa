using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.QuickStart;

/// <summary>在原变量实例上发布声明和值，客户端保留同一个监控项。</summary>
internal static class SampleNodeMetadata
{
    /// <summary>示例变量使用稳定身份，名称变化不替换节点。</summary>
    private static readonly UaNodeId MeasurementId = new("ConfiguredMeasurement", 1);

    /// <summary>逐次发布都用相同客户端句柄关联原监控项。</summary>
    private const uint MeasurementHandle = 1;

    /// <summary>先订阅未确定类型的值，再原位发布标量及数组，并读取新元数据。</summary>
    internal static async Task RunAsync(string endpoint, CancellationToken cancellationToken)
    {
        await using var server = new UaServer("urn:example:node-metadata:server");
        var node = new UaNode(MeasurementId, NodeClass.Variable, new(1, "ConfiguredMeasurement"),
            new("待采样"), UaNodeIds.BaseDataType, new(default(UaVariant)), valueRank: UaValueRanks.Any);
        server.AddressSpace.AddNode(node);
        server.AddressSpace.AddReference(UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, MeasurementId);
        await server.StartAsync(endpoint, cancellationToken);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, cancellationToken);
        await client.OpenSessionAsync(cancellationToken);
        var subscription = await client.CreateSubscriptionAsync(new()
        {
            RequestedPublishingInterval = 25,
            RequestedLifetimeCount = 300,
            RequestedMaxKeepAliveCount = 10,
            PublishingEnabled = true
        }, cancellationToken);
        var created = await client.CreateMonitoredItemsAsync(new()
        {
            SubscriptionId = subscription.SubscriptionId,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest
            {
                ItemToMonitor = new() { NodeId = MeasurementId, AttributeId = UaAttributeIds.Value },
                MonitoringMode = MonitoringMode.Reporting,
                RequestedParameters = new() { ClientHandle = MeasurementHandle, SamplingInterval = 0,
                    QueueSize = 8, DiscardOldest = true }
            } }
        }, cancellationToken);
        if (created.Results is not [{ StatusCode: UaStatusCodes.Good }])
            throw new InvalidOperationException("The metadata sample could not create its monitored item.");
        _ = await ReadNotificationAsync(client, cancellationToken);

        RequireGood(server.AddressSpace.UpdateMetadata(node, new()
        {
            BrowseName = new(1, "Temperature"),
            DisplayName = new("温度"),
            Description = new("设备实时值"),
            DataType = UaNodeIds.Double,
            ValueRank = UaValueRanks.Scalar
        }, new(UaVariant.FromDouble(12.5)), cancellationToken));
        var scalar = await ReadNotificationAsync(client, cancellationToken);
        if (scalar.Value?.GetDouble() != 12.5)
            throw new InvalidOperationException("The original monitored item did not receive the scalar value.");

        var source = new[] { 2, 3, 4 };
        RequireGood(server.AddressSpace.UpdateMetadata(node, new()
        {
            DisplayName = new("温度采样组"),
            DataType = UaNodeIds.Int32,
            ValueRank = UaValueRanks.OneDimension,
            ArrayDimensions = new uint[] { 3 }
        }, new(new UaVariant(UaBuiltInType.Int32, source, true)), cancellationToken));
        source[0] = 99;
        var array = await ReadNotificationAsync(client, cancellationToken);
        if (array.Value is not { Type: UaBuiltInType.Int32, IsArray: true } variant
            || variant.Value is not int[] samples || !samples.SequenceEqual(new[] { 2, 3, 4 }))
            throw new InvalidOperationException("The original monitored item did not receive an owned array.");
        var metadata = await client.ReadAsync(new()
        {
            NodesToRead = new[]
        {
            new ReadValueId { NodeId = MeasurementId, AttributeId = UaAttributeIds.DataType },
            new ReadValueId { NodeId = MeasurementId, AttributeId = UaAttributeIds.ValueRank },
            new ReadValueId { NodeId = MeasurementId, AttributeId = UaAttributeIds.DisplayName }
        }
        }, cancellationToken);
        if (metadata.Results is not { Length: 3 } values || values.Any(static value => value.StatusCode != UaStatusCodes.Good)
            || !Equals(values[0].Value?.Value, UaNodeIds.Int32) || values[1].Value?.GetInt32() != UaValueRanks.OneDimension
            || !Equals(values[2].Value?.Value, new UaLocalizedText("温度采样组")))
            throw new InvalidOperationException("The client did not observe the updated declaration.");
        if (!server.AddressSpace.TryGetNode(MeasurementId, out var current) || !ReferenceEquals(current, node))
            throw new InvalidOperationException("The metadata update replaced the node instance.");
        await client.CloseSessionAsync(new() { DeleteSubscriptions = true }, cancellationToken);
        Console.WriteLine("PASS: the original node and monitored item retained scalar and array metadata updates.");
    }

    /// <summary>跳过保活并消费实际数据通知，逐项检查原句柄和品质。</summary>
    private static async Task<UaDataValue> ReadNotificationAsync(UaClient client, CancellationToken cancellationToken)
    {
        while (true)
        {
            var published = await client.PublishAsync(new(), cancellationToken);
            foreach (var extension in published.NotificationMessage.NotificationData ?? Array.Empty<UaExtensionObject>())
            {
                if (UaMessageEncoding.DecodeExtension(extension) is not DataChangeNotification notification) continue;
                foreach (var item in notification.MonitoredItems ?? Array.Empty<MonitoredItemNotification>())
                    if (item.ClientHandle == MeasurementHandle)
                    {
                        RequireGood(item.Value.StatusCode);
                        return item.Value;
                    }
            }
        }
    }

    /// <summary>逐项状态失败不能作为声明更新或通知成功。</summary>
    private static void RequireGood(uint status)
    {
        if (status != UaStatusCodes.Good)
            throw new UaException(status, "The metadata sample operation failed.");
    }
}
