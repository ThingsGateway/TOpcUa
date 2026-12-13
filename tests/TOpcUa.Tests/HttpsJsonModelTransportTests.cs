using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Models;
using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>Compact JSON经真实TouchSocket TLS传递源生成业务Union和订阅重传，不把完整服务缩为发现往返。</summary>
public sealed class HttpsJsonModelTransportTests
{
    /// <summary>服务端和客户端各自安装静态模型，Int64极值与存在的null分支保留类型身份及独占响应正文。</summary>
    [TestCase(UaHttpServiceMapping.Message)]
    [TestCase(UaHttpServiceMapping.WebApi)]
    public async Task GeneratedBusinessUnionsKeepTypeIdentityWideValuesAndIndependentBodies(UaHttpServiceMapping mapping)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var fixture = new HttpsTouchSocketClientFixture();
        fixture.Server.AddressSpace.RegisterNamespace(CSharpSchema.ExternalUri);
        var index = fixture.Server.AddressSpace.RegisterNamespace(CSharpSchema.NamespaceUri);
        var uris = fixture.Server.AddressSpace.TextEncodingContext.NamespaceUris;
        var serverModel = new CSharpModel(uris);
        var serverContext = new UaTextEncodingContext(uris, modelCodecs: new IUaJsonModelCodec[] { serverModel, new CSharpExternalModel(uris) });
        UaDataTypeModel.Install(fixture.Server.AddressSpace, new[] { serverModel.Choice });
        var valueId = new UaNodeId("JsonChoice", index);
        var methodId = new UaNodeId("JsonEcho", index);
        var initial = new CSharpModel.ChoiceValue { Selection = CSharpModel.ChoiceSelection.Numbers, Numbers = new[] { long.MinValue, long.MaxValue } };
        fixture.Server.AddressSpace.AddNode(new(valueId, NodeClass.Variable, new(index, "Choice"), new("Choice"), serverModel.ChoiceDataTypeId,
            new(new UaVariant(UaBuiltInType.ExtensionObject, serverModel.EncodeChoice(initial))), writable: true));
        var calls = 0;
        var argument = new Argument { Name = "Choice", DataType = serverModel.ChoiceDataTypeId, ValueRank = UaValueRanks.Scalar };
        var method = new UaMethod(new[] { argument }, new[] { argument }, (context, _) =>
        {
            Interlocked.Increment(ref calls);
            return ValueTask.FromResult(new CallMethodResult { OutputArguments = context.InputArguments!.ToArray() });
        });
        fixture.Server.AddressSpace.AddMethod(UaNodeIds.ObjectsFolder, new(methodId, NodeClass.Method, new(index, "Echo"), new("Echo"), method: method),
            new("JsonEcho.Inputs", index), new("JsonEcho.Outputs", index));
        await fixture.StartAsync(UaServiceMessageEncoding.Json, budget.Token, serverContext, mapping);
        var clientModel = new CSharpModel(uris);
        var clientContext = new UaTextEncodingContext(uris, modelCodecs: new IUaJsonModelCodec[] { clientModel, new CSharpExternalModel(uris) });
        using var http = fixture.CreateClient(mapping: mapping);
        await using var client = new UaHttpsClient(fixture.Endpoint, http, new()
        { Transport = new() { MessageEncoding = UaServiceMessageEncoding.Json, JsonContext = clientContext, ServiceMapping = mapping } });
        await client.OpenSessionAsync(budget.Token);
        var original = clientModel.EncodeChoice(initial);
        var echo = await client.CallAsync(new()
        {
            MethodsToCall = new[] { new CallMethodRequest
        { ObjectId = UaNodeIds.ObjectsFolder, MethodId = methodId, InputArguments = new[] { new UaVariant(UaBuiltInType.ExtensionObject, original) } } }
        }, budget.Token);
        var echoResult = echo.Results!.Single();
        Assert.That(echoResult.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var returned = (UaExtensionObject)echoResult.OutputArguments!.Single().Value!;
        Assert.That(returned.EncodingId, Is.EqualTo(clientModel.ChoiceBinaryEncodingId));
        Assert.That(returned.Body, Is.Not.SameAs(original.Body));
        Assert.That(clientModel.DecodeChoice(returned).Numbers, Is.EqualTo(new[] { long.MinValue, long.MaxValue }));
        original.Body!.AsSpan().Clear(); returned.Body!.AsSpan().Clear();
        var read = new ReadRequest { NodesToRead = new[] { new ReadValueId { NodeId = valueId, AttributeId = UaAttributeIds.Value } } };
        var before = await client.ReadAsync(read, budget.Token);
        var beforeResult = before.Results!.Single();
        Assert.That(beforeResult.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var stored = (UaExtensionObject)beforeResult.Value!.Value.Value!;
        Assert.That(clientModel.DecodeChoice(stored).Numbers, Is.EqualTo(new[] { long.MinValue, long.MaxValue }));
        var selected = new CSharpModel.ChoiceValue { Selection = CSharpModel.ChoiceSelection.Text, Text = null };
        var write = await client.WriteAsync(new()
        {
            NodesToWrite = new[] { new WriteValue { NodeId = valueId, AttributeId = UaAttributeIds.Value,
            Value = new(new UaVariant(UaBuiltInType.ExtensionObject, clientModel.EncodeChoice(selected))) } }
        }, budget.Token);
        Assert.That(write.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        var after = await client.ReadAsync(read, budget.Token);
        var afterResult = after.Results!.Single();
        Assert.That(afterResult.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var actual = clientModel.DecodeChoice((UaExtensionObject)afterResult.Value!.Value.Value!);
        Assert.That(actual.Selection, Is.EqualTo(CSharpModel.ChoiceSelection.Text));
        Assert.That(actual.Text, Is.Null);
        Assert.That(clientModel.DecodeChoice(stored).Numbers, Is.EqualTo(new[] { long.MinValue, long.MaxValue }));
        Assert.That(Volatile.Read(ref calls), Is.EqualTo(1));
        await client.CloseSessionAsync(budget.Token);
    }

    /// <summary>长轮询Publish不阻塞其它连接的Read，真实JSON通知及Republish拥有准确句柄、序列号和原订阅数据。</summary>
    [TestCase(UaHttpServiceMapping.Message)]
    [TestCase(UaHttpServiceMapping.WebApi)]
    public async Task JsonPublishAndRepublishShareTheOriginalSubscriptionRuntime(UaHttpServiceMapping mapping)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var clock = new HandshakeClock();
        await using var fixture = new HttpsTouchSocketClientFixture(timeProvider: clock);
        await fixture.StartAsync(UaServiceMessageEncoding.Json, budget.Token, mapping: mapping);
        using var http = fixture.CreateClient(maximumConnections: 2, mapping: mapping);
        await using var client = new UaHttpsClient(fixture.Endpoint, http, new()
        { Transport = new() { MessageEncoding = UaServiceMessageEncoding.Json, JsonContext = fixture.Server.AddressSpace.TextEncodingContext, ServiceMapping = mapping } });
        await client.OpenSessionAsync(budget.Token);
        var subscription = await client.CreateSubscriptionAsync(new()
        { RequestedPublishingInterval = 20, RequestedMaxKeepAliveCount = 100, RequestedLifetimeCount = 300, PublishingEnabled = true }, budget.Token);
        var monitored = await client.CreateMonitoredItemsAsync(new()
        {
            SubscriptionId = subscription.SubscriptionId,
            TimestampsToReturn = TimestampsToReturn.Both,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest
            {
                ItemToMonitor = new() { NodeId = HttpsTouchSocketClientFixture.ValueId, AttributeId = UaAttributeIds.Value }, MonitoringMode = MonitoringMode.Reporting,
                RequestedParameters = new() { ClientHandle = 27, SamplingInterval = 10, QueueSize = 2, DiscardOldest = true }
            } }
        }, budget.Token);
        Assert.That(monitored.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var publish = client.PublishAsync(new(), budget.Token).AsTask();
        Assert.That(publish.IsCompleted, Is.False);
        var read = await client.ReadAsync(new()
        {
            NodesToRead = new[] { new ReadValueId
        { NodeId = HttpsTouchSocketClientFixture.ValueId, AttributeId = UaAttributeIds.Value } }
        }, budget.Token);
        Assert.That(HttpsClientTests.Value(read), Is.EqualTo(19));
        clock.Advance(TimeSpan.FromMilliseconds(20));
        fixture.Server.Subscriptions.ProcessDueWork();
        var delivered = await publish.WaitAsync(budget.Token);
        Assert.That(delivered.SubscriptionId, Is.EqualTo(subscription.SubscriptionId));
        var extension = delivered.NotificationMessage.NotificationData!.Single();
        var change = (DataChangeNotification)UaMessageEncoding.DecodeExtension(extension)!;
        var item = change.MonitoredItems!.Single();
        Assert.That(item.ClientHandle, Is.EqualTo(27));
        Assert.That(item.Value.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(item.Value.Value!.Value.GetInt32(), Is.EqualTo(19));
        var replay = await client.RepublishAsync(new()
        { SubscriptionId = subscription.SubscriptionId, RetransmitSequenceNumber = delivered.NotificationMessage.SequenceNumber }, budget.Token);
        Assert.That(replay.NotificationMessage.SequenceNumber, Is.EqualTo(delivered.NotificationMessage.SequenceNumber));
        Assert.That(replay.NotificationMessage.NotificationData!.Single().Body, Is.EqualTo(extension.Body).And.Not.SameAs(extension.Body));
        var removed = await client.DeleteSubscriptionsAsync(new() { SubscriptionIds = new[] { subscription.SubscriptionId } }, budget.Token);
        Assert.That(removed.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        await client.CloseSessionAsync(budget.Token);
    }
}
