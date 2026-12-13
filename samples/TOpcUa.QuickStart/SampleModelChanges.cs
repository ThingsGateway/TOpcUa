using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.QuickStart;

/// <summary>
/// 同会话模型更新示例，通过真实方法提交类型事务并由统一通知流触发重新发现。
/// </summary>
internal static class SampleModelChanges
{
    /// <summary>
    /// 动态类型、编码和更新方法具有独立业务身份，客户端不预生成此服务器模型。
    /// </summary>
    private static readonly UaNodeId TypeId = new("ReloadableType", 1), EncodingId = new("ReloadableType.Binary", 1),
        UpdateId = new("ChangeModelWidth", 1), InputsId = new("ChangeModelWidth.InputArguments", 1),
        OutputsId = new("ChangeModelWidth.OutputArguments", 1), VersionId = new("ReloadableType.NodeVersion", 1),
        ManagedId = new("ReloadableModel.ManagedValue", 1);

    /// <summary>
    /// 模型通知在会话统一流中使用独立监控句柄。
    /// </summary>
    private const uint ModelHandle = 24;

    /// <summary>
    /// 安装可替换的模型及显式更新方法，字段布局和全部关系通过一次地址空间事务发布。
    /// </summary>
    internal static void Install(UaServer server)
    {
        server.AddressSpace.AddNode(Model(UaNodeIds.Int32));
        server.AddressSpace.AddNode(new UaNode(EncodingId, NodeClass.Object, new UaQualifiedName(0, UaXmlNames.DefaultBinary),
            new UaLocalizedText(UaXmlNames.DefaultBinary)));
        server.AddressSpace.AddNode(new UaNode(VersionId, NodeClass.Variable, new UaQualifiedName(0, "NodeVersion"),
            new UaLocalizedText("NodeVersion"), UaNodeIds.String, new UaDataValue(new UaVariant(UaBuiltInType.String, "1")),
            typeDefinition: UaNodeIds.PropertyType));
        server.AddressSpace.AddReference(UaNodeIds.Structure, UaNodeIds.HasSubtype, TypeId);
        server.AddressSpace.AddReference(TypeId, UaNodeIds.HasEncoding, EncodingId);
        server.AddressSpace.AddReference(TypeId, UaNodeIds.HasProperty, VersionId);
        var method = new UaMethod(new[]
        {
            new Argument { Name = "UseInt64", DataType = UaNodeIds.Boolean, ValueRank = UaValueRanks.Scalar }
        }, new[]
        {
            new Argument { Name = "ModelVersion", DataType = UaNodeIds.Int64, ValueRank = UaValueRanks.Scalar }
        }, (context, token) =>
        {
            var type = context.InputArguments.Span[0].GetBoolean() ? UaNodeIds.Int64 : UaNodeIds.Int32;
            var result = server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(new[] { Model(type) }, new[] { TypeId }, new[]
            {
                new UaModelReference(UaNodeIds.Structure, UaNodeIds.HasSubtype, TypeId),
                new UaModelReference(TypeId, UaNodeIds.HasEncoding, EncodingId),
                new UaModelReference(TypeId, UaNodeIds.HasProperty, VersionId)
            }), token);
            return ValueTask.FromResult(new CallMethodResult { OutputArguments = new[] { UaVariant.FromInt64(result.Version) } });
        });
        server.AddressSpace.AddMethod(UaNodeIds.Server, new UaNode(UpdateId, NodeClass.Method,
            new UaQualifiedName(1, "ChangeModelWidth"), new UaLocalizedText("ChangeModelWidth"), method: method), InputsId, OutputsId);
    }

    /// <summary>
    /// 在线加载初始布局，订阅后修改线宽，再证明新目录拒绝旧值且能够编码新值。
    /// </summary>
    internal static async Task VerifyAsync(UaClient client, CancellationToken token)
    {
        await ChangeWidthAsync(client, false, token);
        var version = await ReadVersionAsync(client, token);
        using var loader = new UaComplexTypeLoader(client);
        var before = await loader.LoadAsync(TypeId, token);
        var oldValue = new UaStructureValue(before) { ["Number"] = int.MaxValue };
        var subscription = (await client.CreateSubscriptionAsync(new CreateSubscriptionRequest
        {
            RequestedPublishingInterval = 20,
            RequestedMaxKeepAliveCount = 10,
            RequestedLifetimeCount = 300,
            PublishingEnabled = true
        }, token)).SubscriptionId;
        try
        {
            var monitored = await client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
            {
                SubscriptionId = subscription,
                ItemsToCreate = new[] { new MonitoredItemCreateRequest
                {
                    ItemToMonitor = new ReadValueId { NodeId = UaNodeIds.Server, AttributeId = UaAttributeIds.EventNotifier },
                    MonitoringMode = MonitoringMode.Reporting, RequestedParameters = new MonitoringParameters
                    {
                        ClientHandle = ModelHandle, QueueSize = 8, DiscardOldest = true,
                        Filter = UaMessageEncoding.EncodeExtension(UaPublishStream.CreateModelChangeFilter())
                    }
                } }
            }, token);
            if (monitored.Results!.Single().StatusCode != UaStatusCodes.Good)
                throw new UaException(monitored.Results!.Single().StatusCode, "The model monitor was rejected.");
            var stream = new UaPublishStream(client);
            stream.WatchModelChanges(subscription, ModelHandle, loader);
            await using var reader = stream.ReadAllAsync(token).GetAsyncEnumerator();
            await ChangeWidthAsync(client, true, token);
            if (await ReadVersionAsync(client, token) == version)
                throw new InvalidOperationException("The committed model retained its previous NodeVersion.");
            if (!await reader.MoveNextAsync() || reader.Current.SubscriptionId != subscription || loader.Registry.GetDescriptors().Count != 0)
                throw new InvalidOperationException("The model notification did not invalidate the matching loader.");
            var after = await loader.LoadAsync(TypeId, token);
            if (after.Fields.Single().DataTypeId != UaNodeIds.Int64 || ReferenceEquals(before, after))
                throw new InvalidOperationException("The client retained an outdated model layout.");
            try
            {
                loader.Registry.Encode(oldValue);
                throw new InvalidOperationException("The retired model value was accepted.");
            }
            catch (UaException exception) when (exception.StatusCode == UaStatusCodes.BadTypeMismatch)
            {
            }
            var encoded = loader.Registry.Encode(new UaStructureValue(after) { ["Number"] = long.MaxValue });
            if (encoded.EncodingId != EncodingId || loader.Registry.Decode(encoded)!["Number"] is not long value || value != long.MaxValue)
                throw new InvalidOperationException("The updated model did not preserve its Int64 value.");
            Console.WriteLine("PASS: model transaction Int32 -> Int64; ModelChange invalidated the loader; retired values rejected.");
            Console.WriteLine("PASS: NodeVersion changed with the committed model; the client compared opaque strings.");
            await VerifyManagedChangesAsync(client, reader, loader, subscription, token);
        }
        finally
        {
            var deleted = await client.DeleteSubscriptionsAsync(new DeleteSubscriptionsRequest { SubscriptionIds = new[] { subscription } }, CancellationToken.None);
            if (deleted.Results!.Single() != UaStatusCodes.Good)
                throw new UaException(deleted.Results!.Single(), "The model subscription could not be deleted.");
        }
    }

    /// <summary>
    /// 只有服务结果和返回版本均有效时才继续等待模型事件，不以方法已返回代替模型已改变。
    /// </summary>
    private static async Task ChangeWidthAsync(UaClient client, bool useInt64, CancellationToken token)
    {
        var response = await client.CallAsync(new CallRequest
        {
            MethodsToCall = new[] { new CallMethodRequest
        {
            ObjectId = UaNodeIds.Server, MethodId = UpdateId, InputArguments = new[] { UaVariant.FromBoolean(useInt64) }
        } }
        }, token);
        var result = response.Results!.Single();
        if (result.StatusCode != UaStatusCodes.Good || result.OutputArguments is not { Length: 1 } values || values[0].GetInt64() <= 0)
            throw new InvalidOperationException("The model update method did not commit a valid version.");
    }

    /// <summary>
    /// 标准版本是不透明字符串，消费者检查服务及逐项结果后只比较相等性，不依赖服务器计数格式。
    /// </summary>
    private static async Task<string> ReadVersionAsync(UaClient client, CancellationToken token)
    {
        var response = await client.ReadAsync(new ReadRequest
        {
            NodesToRead = new[]
        {
            new ReadValueId { NodeId = VersionId, AttributeId = UaAttributeIds.Value }
        }
        }, token);
        if (response.ResponseHeader.ServiceResult != UaStatusCodes.Good || response.Results is not { Length: 1 } values
            || values[0].StatusCode != UaStatusCodes.Good || values[0].Value is not { Type: UaBuiltInType.String, IsArray: false } value
            || value.Value is not string { Length: > 0 } version)
            throw new InvalidOperationException("The model NodeVersion did not contain a readable scalar string.");
        return version;
    }

    /// <summary>
    /// 标准单项管理自动通知同一模型流，创建值必须真实可读，删除后旧身份必须被拒绝。
    /// </summary>
    private static async Task VerifyManagedChangesAsync(UaClient client, IAsyncEnumerator<UaPublishedNotification> notifications,
        UaComplexTypeLoader loader, uint subscription, CancellationToken token)
    {
        var created = await client.AddNodesAsync(new AddNodesRequest
        {
            NodesToAdd = new[] { new AddNodesItem
        {
            ParentNodeId = new UaExpandedNodeId(UaNodeIds.ObjectsFolder), ReferenceTypeId = UaNodeIds.Organizes,
            RequestedNewNodeId = new UaExpandedNodeId(ManagedId), BrowseName = new UaQualifiedName(1, "ManagedValue"),
            NodeClass = NodeClass.Variable, NodeAttributes = UaMessageEncoding.EncodeExtension(new VariableAttributes
            {
                SpecifiedAttributes = (uint)(NodeAttributesMask.DataType | NodeAttributesMask.ValueRank | NodeAttributesMask.Value),
                DataType = UaNodeIds.Int32, ValueRank = UaValueRanks.Scalar, Value = UaVariant.FromInt32(17)
            })
        } }
        }, token);
        if (created.Results is not { Length: 1 } results || results[0].StatusCode != UaStatusCodes.Good || results[0].AddedNodeId != ManagedId)
            throw new InvalidOperationException("The managed model value was not created.");
        try
        {
            if (!await notifications.MoveNextAsync() || notifications.Current.SubscriptionId != subscription || loader.Registry.GetDescriptors().Count != 0)
                throw new InvalidOperationException("The AddNodes event did not invalidate the model loader.");
            var read = await client.ReadAsync(new ReadRequest
            {
                NodesToRead = new[]
                { new ReadValueId { NodeId = ManagedId, AttributeId = UaAttributeIds.Value } }
            }, token);
            if (read.Results is not { Length: 1 } values || values[0].StatusCode != UaStatusCodes.Good || values[0].Value?.GetInt32() != 17)
                throw new InvalidOperationException("The managed model value could not be read exactly.");
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var deleted = await client.DeleteNodesAsync(new DeleteNodesRequest
            {
                NodesToDelete = new[]
                { new DeleteNodesItem { NodeId = ManagedId, DeleteTargetReferences = true } }
            }, cleanup.Token);
            if (deleted.Results is not { Length: 1 } statuses || statuses[0] != UaStatusCodes.Good)
                throw new InvalidOperationException("The managed model value could not be deleted.");
        }
        if (!await notifications.MoveNextAsync() || notifications.Current.SubscriptionId != subscription)
            throw new InvalidOperationException("The DeleteNodes model event was not delivered.");
        var missing = await client.ReadAsync(new ReadRequest
        {
            NodesToRead = new[]
            { new ReadValueId { NodeId = ManagedId, AttributeId = UaAttributeIds.Value } }
        }, token);
        if (missing.Results is not { Length: 1 } retired || retired[0].StatusCode != UaStatusCodes.BadNodeIdUnknown)
            throw new InvalidOperationException("The retired managed model value remained readable.");
        Console.WriteLine("PASS: AddNodes/DeleteNodes emitted model events; the exact value was readable before retirement.");
    }

    /// <summary>
    /// 数据类型定义和 Binary 编码身份保持稳定，字段线宽由一次完整模型事务替换。
    /// </summary>
    private static UaNode Model(UaNodeId fieldType) => new(TypeId, NodeClass.DataType,
        new UaQualifiedName(1, "ReloadableType"), new UaLocalizedText("ReloadableType"), dataTypeDefinition: new StructureDefinition
        {
            BaseDataType = UaNodeIds.Structure,
            DefaultEncodingId = EncodingId,
            Fields = new[] { new StructureField { Name = "Number", DataType = fieldType, ValueRank = UaValueRanks.Scalar } }
        });
}
