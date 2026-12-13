using System;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;
using TOpcUa.QuickStart.Models;

namespace TOpcUa.QuickStart;

/// <summary>原始class和JsonNode共用同一个UA复杂类型，直接代码安装地址空间并经真实TCP发现、读取和发布更新。</summary>
internal static class SampleNodeValues
{
    /// <summary>不加载NodeSet，显式目录决定类型身份；错误JSON保持当前值，订阅返回真实ExtensionObject。</summary>
    internal static async Task RunAsync(string endpoint, CancellationToken cancellationToken)
    {
        if (JsonSerializer.IsReflectionEnabledByDefault)
            throw new InvalidOperationException("Run this example with JSON reflection disabled.");
        await using var server = new UaServer("urn:example:node-values:server"); var space = server.AddressSpace;
        var index = space.RegisterNamespace(Telemetry.NamespaceUri); var model = new TelemetryModel(space.TextEncodingContext.NamespaceUris);
        UaDataTypeModel.Install(space, model.Descriptors);
        var binding = model.CreateTelemetryClassBinding(); var source = new Telemetry { Sequence = ulong.MaxValue, Samples = new[] { 1.5, -2.5 }, HasLabel = true };
        var variable = new UaNodeId("CurrentTelemetry", index);
        var node = UaNode.CreateVariable(variable, new(index, "CurrentTelemetry"), new("设备采样"), source, binding);
        space.AddNode(node); space.AddReference(UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, variable); source.Samples[0] = 99;
        await server.StartAsync(endpoint, cancellationToken);
        await using var client = new UaClient(); await client.ConnectAsync(endpoint, cancellationToken); await client.OpenSessionAsync(cancellationToken);
        using var loader = new UaComplexTypeLoader(client); await loader.LoadAsync(model.TelemetryDataTypeId, cancellationToken);
        var first = loader.Registry.Decode(await ReadAsync(client, variable, cancellationToken))!;
        if (!Equals(first["Sequence"], ulong.MaxValue) || first["Samples"] is not double[] samples || !samples.SequenceEqual(new[] { 1.5, -2.5 }))
            throw new InvalidOperationException("The original class was not published as an owned structured value.");
        var subscription = await client.CreateSubscriptionAsync(new()
        {
            RequestedPublishingInterval = 25,
            RequestedMaxKeepAliveCount = 10,
            RequestedLifetimeCount = 100,
            PublishingEnabled = true
        }, cancellationToken);
        var monitored = await client.CreateMonitoredItemsAsync(new()
        {
            SubscriptionId = subscription.SubscriptionId,
            ItemsToCreate = new[] {
            new MonitoredItemCreateRequest { ItemToMonitor = new() { NodeId = variable, AttributeId = UaAttributeIds.Value },
                MonitoringMode = MonitoringMode.Reporting, RequestedParameters = new() { ClientHandle = 1, SamplingInterval = 0, QueueSize = 8, DiscardOldest = true } } }
        }, cancellationToken);
        if (monitored.Results is not [{ StatusCode: UaStatusCodes.Good }]) throw new InvalidOperationException("The structured variable monitored item was not created.");
        await client.PublishAsync(new(), cancellationToken);
        var registry = new UaComplexTypeRegistry(); registry.Register(model.Descriptors);
        var jsonBinding = UaJsonNodeValueBinding.Structure(registry, model.TelemetryDataTypeId, space.TextEncodingContext);
        JsonNode? json = JsonNode.Parse("""{"Sequence":42,"Samples":[3.5,4.5],"Label":"JSON"}"""); node.UpdateValue(json, jsonBinding);
        var update = await client.PublishAsync(new(), cancellationToken);
        var changes = (DataChangeNotification)UaMessageEncoding.DecodeExtension(update.NotificationMessage.NotificationData!.Single())!;
        if (changes.MonitoredItems is not [{ ClientHandle: 1, Value.StatusCode: UaStatusCodes.Good }] || changes.MonitoredItems[0].Value.Value?.Type != UaBuiltInType.ExtensionObject)
            throw new InvalidOperationException("The JSON update was not published as a structured notification.");
        var notified = loader.Registry.Decode((UaExtensionObject)changes.MonitoredItems[0].Value.Value!.Value.Value!)!;
        if (!Equals(notified["Sequence"], 42UL) || !Equals(notified["Label"], "JSON")) throw new InvalidOperationException("The structured notification lost its exact fields.");
        try { node.UpdateValue(JsonNode.Parse("""{"Sequence":"wrong","Samples":[]}"""), jsonBinding); throw new InvalidOperationException("Invalid JSON was accepted."); }
        catch (UaException exception) when (exception.StatusCode == UaStatusCodes.BadTypeMismatch) { }
        if (!Equals(loader.Registry.Decode(await ReadAsync(client, variable, cancellationToken))!["Sequence"], 42UL))
            throw new InvalidOperationException("An invalid update changed the current value.");
        node.UpdateValue(new Telemetry { Sequence = 43, Samples = Array.Empty<double>() }, binding);
        if (!Equals(model.DecodeTelemetry(await ReadAsync(client, variable, cancellationToken)).Sequence, 43UL))
            throw new InvalidOperationException("A subsequent class update did not recover correctly.");
        await client.CloseSessionAsync(new() { DeleteSubscriptions = true }, cancellationToken);
        Console.WriteLine("PASS: source-generated class, direct AddressSpace model, JSON structure, independent type discovery, owned values, notifications and failed update recovery.");
    }

    /// <summary>读取必须有准确Good结果和ExtensionObject类型，不能以文本比较掩盖类型降级。</summary>
    private static async Task<UaExtensionObject> ReadAsync(UaClient client, UaNodeId variable, CancellationToken cancellationToken)
    {
        var response = await client.ReadAsync(new() { NodesToRead = new[] { new ReadValueId { NodeId = variable, AttributeId = UaAttributeIds.Value } } }, cancellationToken);
        if (response.Results is not [{ StatusCode: UaStatusCodes.Good }] || response.Results[0].Value?.Type != UaBuiltInType.ExtensionObject)
            throw new InvalidOperationException("The structured variable read failed.");
        return (UaExtensionObject)response.Results[0].Value!.Value.Value!;
    }
}
