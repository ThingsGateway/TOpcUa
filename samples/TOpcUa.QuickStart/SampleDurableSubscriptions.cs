using System;
using System.Buffers;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.QuickStart;

/// <summary>
/// 两次独立进程用文件检查点恢复安全订阅，客户端凭据不进入检查点，回执仅核对旧消息与监控身份。
/// </summary>
internal static class SampleDurableSubscriptions
{
    /// <summary>
    /// 业务节点与句柄在两次进程之间保持不变，标准方法和属性使用生成常量。
    /// </summary>
    private static readonly UaNodeId SourceId = new("DurableValue", 1);

    /// <summary>
    /// 客户端关联句柄必须由恢复后的标准方法和数据通知同时验证。
    /// </summary>
    private const uint ClientHandle = 73;

    /// <summary>
    /// 回执只保存一条小通知，读取真实文件长度后才分配，避免任意文件造成无界分配。
    /// </summary>
    private const int MaximumReceiptBytes = 64 * 1024;

    /// <summary>
    /// 明确区分示例回执与服务器检查点，两种文件均不采用反射序列化。
    /// </summary>
    private const string ReceiptFormat = "TOpcUa.DurableSample.1";

    /// <summary>
    /// 写入阶段只接受新路径，读取阶段复用相同应用证书和模型；服务器先于外层存储释放租约。
    /// </summary>
    internal static async Task RunAsync(string endpoint, string identities, string checkpoint, bool restore, CancellationToken cancellationToken)
    {
        checkpoint = Path.GetFullPath(checkpoint);
        var receiptPath = checkpoint + ".receipt";
        if (!restore && (File.Exists(checkpoint) || File.Exists(receiptPath)))
            throw new IOException("The write phase requires a new checkpoint and receipt path.");
        var receipt = restore ? await ReadReceiptAsync(receiptPath, cancellationToken) : default;
        using var serverSecurity = new SampleSecurity(identities, "SignAndEncrypt", true);
        using var clientSecurity = new SampleSecurity(identities, "SignAndEncrypt", false);
        await using var store = new UaFileDurableSubscriptionStore(checkpoint);
        await using var server = serverSecurity.CreateServer(durableSubscriptions: new UaDurableSubscriptionOptions { Store = store });
        var source = new UaNode(SourceId, NodeClass.Variable, new UaQualifiedName(1, "DurableValue"), default,
            UaNodeIds.Int32, new UaDataValue(UaVariant.FromInt32(17), SourceTimestamp: DateTime.UtcNow));
        server.AddressSpace.AddNode(source);
        server.AddressSpace.AddReference(UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, SourceId);
        await server.StartAsync(endpoint, cancellationToken);
        await using var client = clientSecurity.CreateClient();
        await client.ConnectAsync(endpoint, cancellationToken);
        await client.OpenSessionAsync(cancellationToken);
        if (restore)
        {
            await VerifyRestoredAsync(client, server, source, receipt.Subscription, receipt.Item, receipt.Message!, cancellationToken);
            Console.WriteLine("PASS: a new process restored exact handles and unacknowledged bytes; transfer, acknowledgement, new value and deletion succeeded.");
        }
        else
        {
            await WriteAsync(client, server, receiptPath, cancellationToken);
            Console.WriteLine("PASS: a durable subscription and its unacknowledged notification were committed to disk; run durable-read in a new process.");
        }
    }

    /// <summary>
    /// 创建空订阅后先调用标准持久方法，再安装监控项；保留未确认消息并等待服务器检查点真正提交。
    /// </summary>
    private static async Task WriteAsync(UaClient client, UaServer server, string receiptPath, CancellationToken cancellationToken)
    {
        var subscription = (await client.CreateSubscriptionAsync(new CreateSubscriptionRequest
        {
            RequestedPublishingInterval = 20,
            RequestedMaxKeepAliveCount = 100,
            RequestedLifetimeCount = 1000,
            PublishingEnabled = true
        }, cancellationToken)).SubscriptionId;
        var hours = await new UaSubscriptionClient(client).SetSubscriptionDurableAsync(subscription, 1, cancellationToken);
        if (hours != 1) throw new InvalidOperationException("The sample durable lifetime was not accepted.");
        var created = await client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
        {
            SubscriptionId = subscription,
            TimestampsToReturn = TimestampsToReturn.Both,
            ItemsToCreate = new[]
            {
                new MonitoredItemCreateRequest
                {
                    ItemToMonitor = new ReadValueId { NodeId = SourceId, AttributeId = UaAttributeIds.Value },
                    MonitoringMode = MonitoringMode.Reporting, RequestedParameters = new MonitoringParameters
                        { ClientHandle = ClientHandle, SamplingInterval = 20, QueueSize = 4, DiscardOldest = true }
                }
            }
        }, cancellationToken);
        var item = created.Results?.Single() ?? throw new InvalidOperationException("The sample monitor result is missing.");
        RequireGood(item.StatusCode);
        var notification = await NextValueAsync(client, subscription, 17, Array.Empty<SubscriptionAcknowledgement>(), cancellationToken);
        await server.SaveSubscriptionCheckpointAsync(cancellationToken);
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer, ReceiptLimits());
        writer.WriteString(ReceiptFormat);
        writer.WriteUInt32(subscription);
        writer.WriteUInt32(item.MonitoredItemId);
        notification.Encode(ref writer);
        await using var file = new FileStream(receiptPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await file.WriteAsync(buffer.WrittenMemory, cancellationToken);
        await file.FlushAsync(cancellationToken);
        file.Flush(flushToDisk: true);
    }

    /// <summary>
    /// 相同安全应用以新Session转移，精确重传后确认旧序号，取得新值并删除订阅，保存空目录避免残留。
    /// </summary>
    private static async Task VerifyRestoredAsync(UaClient client, UaServer server, UaNode source, uint subscription,
        uint item, NotificationMessage message, CancellationToken cancellationToken)
    {
        var transfer = (await client.TransferSubscriptionsAsync(new TransferSubscriptionsRequest
        { SubscriptionIds = new[] { subscription } }, cancellationToken)).Results?.Single()
            ?? throw new InvalidOperationException("The sample transfer result is missing.");
        RequireGood(transfer.StatusCode);
        if (transfer.AvailableSequenceNumbers?.Contains(message.SequenceNumber) != true)
            throw new InvalidOperationException("The restored retransmission sequence is missing.");
        var handles = await new UaSubscriptionClient(client).GetMonitoredItemsAsync(subscription, cancellationToken);
        if (!handles.ServerHandles.Span.SequenceEqual(new[] { item }) || !handles.ClientHandles.Span.SequenceEqual(new[] { ClientHandle }))
            throw new InvalidOperationException("The restored monitor handles changed across processes.");
        var replay = await client.RepublishAsync(new RepublishRequest
        { SubscriptionId = subscription, RetransmitSequenceNumber = message.SequenceNumber }, cancellationToken);
        if (!Encode(replay.NotificationMessage).AsSpan().SequenceEqual(Encode(message)))
            throw new InvalidOperationException("The restored notification changed its original bytes, sequence or timestamp.");
        source.UpdateValue(new UaDataValue(UaVariant.FromInt32(99), SourceTimestamp: DateTime.UtcNow));
        var next = await NextValueAsync(client, subscription, 99, new[] { new SubscriptionAcknowledgement
            { SubscriptionId = subscription, SequenceNumber = message.SequenceNumber } }, cancellationToken);
        if (next.SequenceNumber == message.SequenceNumber)
            throw new InvalidOperationException("The new value reused an already published sequence.");
        var removed = await client.DeleteSubscriptionsAsync(new DeleteSubscriptionsRequest
        { SubscriptionIds = new[] { subscription } }, cancellationToken);
        RequireGood(removed.Results?.Single() ?? UaStatusCodes.BadDecodingError);
        await server.SaveSubscriptionCheckpointAsync(cancellationToken);
    }

    /// <summary>
    /// 合法保活继续等待，但确认只提交一次；业务通知必须来自正确订阅、唯一句柄和目标Int32值。
    /// </summary>
    private static async Task<NotificationMessage> NextValueAsync(UaClient client, uint subscription, int value,
        SubscriptionAcknowledgement[] acknowledgements, CancellationToken cancellationToken)
    {
        while (true)
        {
            var response = await client.PublishAsync(new PublishRequest { SubscriptionAcknowledgements = acknowledgements }, cancellationToken);
            if (response.SubscriptionId != subscription || response.Results == null || response.Results.Length != acknowledgements.Length
                || response.Results.Any(status => status != UaStatusCodes.Good))
                throw new InvalidOperationException("The sample publish or acknowledgement did not match its subscription.");
            acknowledgements = Array.Empty<SubscriptionAcknowledgement>();
            if (response.NotificationMessage.NotificationData is not { Length: > 0 } bodies) continue;
            if (bodies.Length != 1 || UaMessageEncoding.DecodeExtension(bodies[0]) is not DataChangeNotification data
                || data.MonitoredItems is not { Length: 1 } items || items[0].ClientHandle != ClientHandle
                || items[0].Value.StatusCode != UaStatusCodes.Good || items[0].Value.Value?.GetInt32() != value)
                throw new InvalidOperationException("The sample publish did not contain its exact monitored value.");
            return response.NotificationMessage;
        }
    }

    /// <summary>
    /// 回执使用与线上同一源生成通知codec，不能通过共享对象图或重新构造替代消息掩盖恢复缺失。
    /// </summary>
    private static byte[] Encode(NotificationMessage message)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer, ReceiptLimits());
        message.Encode(ref writer);
        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>
    /// 从有界实际文件读取订阅、监控项和原通知，所有内容必须被完整消费，损坏回执不能继续联网。
    /// </summary>
    private static async Task<(uint Subscription, uint Item, NotificationMessage Message)> ReadReceiptAsync(string path, CancellationToken cancellationToken)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length is <= 0 or > MaximumReceiptBytes) throw new InvalidDataException("The sample receipt exceeds its byte budget.");
        var bytes = new byte[(int)file.Length];
        await file.ReadExactlyAsync(bytes, cancellationToken);
        var reader = new UaBinaryReader(bytes, ReceiptLimits());
        if (reader.ReadString() != ReceiptFormat) throw new InvalidDataException("The sample receipt format is invalid.");
        var subscription = reader.ReadUInt32();
        var item = reader.ReadUInt32();
        var message = UaProtocolCodec.ReadNotificationMessage(ref reader);
        reader.EnsureEnd();
        if (subscription == 0 || item == 0 || message.SequenceNumber == 0)
            throw new InvalidDataException("The sample receipt has an invalid subscription, item or sequence.");
        return (subscription, item, message);
    }

    /// <summary>
    /// 编码和解码共用同一小回执预算，数组和正文不能通过嵌套绕过容量约束。
    /// </summary>
    private static UaEncodingLimits ReceiptLimits() => new(MaximumReceiptBytes, MaximumReceiptBytes);

    /// <summary>
    /// 逐项状态必须成功，服务包络成功不能替代监控、转移和删除的业务结果。
    /// </summary>
    private static void RequireGood(uint status)
    {
        if (status != UaStatusCodes.Good) throw new UaException(status, "The durable sample operation failed.");
    }
}
