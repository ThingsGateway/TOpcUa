using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>核对服务端原位更新的原子校验、所有权、声明版本和真实订阅存续。</summary>
public sealed class NodeMetadataUpdateTests
{
    /// <summary>业务节点和其版本属性均使用固定字符串身份，替换仍沿用相同节点编号。</summary>
    private static readonly UaNodeId Signal = new("metadata-signal", 1), Version = new("metadata-version", 1),
        Object = new("metadata-object", 1), VariableType = new("metadata-variable-type", 1);

    /// <summary>值与声明分别订阅，客户端句柄用于确认原监控项持续交付。</summary>
    private const uint ValueHandle = 41, TypeHandle = 42, NameHandle = 43;

    /// <summary>显示名覆写保留说明的回退关系，协议属性写入与宿主更新交错时权限和其余显示字段保持原值。</summary>
    [Test]
    public void PresentationChangesPreserveDescriptionsAndAttributePermissions()
    {
        var space = CreateSpace();
        var node = AddVariable(space, new(UaVariant.FromInt32(7)), options: new()
        {
            WriteMask = (uint)(AttributeWriteMask.DisplayName | AttributeWriteMask.Description),
            UserWriteMask = (uint)(AttributeWriteMask.DisplayName | AttributeWriteMask.Description)
        });
        Assert.That(space.UpdateMetadata(node, new() { DisplayName = new("Owner") }), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(node.Read(UaAttributeIds.Description).Value!.Value.Value, Is.EqualTo(new UaLocalizedText("Owner")));
        Assert.That(space.WriteAttribute(new()
        {
            NodeId = Signal,
            AttributeId = UaAttributeIds.Description,
            Value = new(new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText("Explicit")))
        }, DateTime.UtcNow, null),
            Is.EqualTo(UaStatusCodes.Good));
        Assert.That(space.UpdateMetadata(node, new()
        {
            BrowseName = new(1, "Browsed"),
            DisplayName = new("Next"),
            AccessLevel = AccessLevelType.CurrentRead
        }), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(node.BrowseName, Is.EqualTo(new UaQualifiedName(1, "Browsed")));
        Assert.That(node.Read(UaAttributeIds.Description).Value!.Value.Value, Is.EqualTo(new UaLocalizedText("Explicit")));
        Assert.That(space.WriteAttribute(new()
        {
            NodeId = Signal,
            AttributeId = UaAttributeIds.DisplayName,
            Value = new(new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText("Client")))
        }, DateTime.UtcNow, null),
            Is.EqualTo(UaStatusCodes.Good));
        Assert.That(node.DisplayName, Is.EqualTo(new UaLocalizedText("Client")));
        Assert.That(node.BrowseName, Is.EqualTo(new UaQualifiedName(1, "Browsed")));
        Assert.That(node.Read(UaAttributeIds.Description).Value!.Value.Value, Is.EqualTo(new UaLocalizedText("Explicit")));
        Assert.That(node.Writable, Is.False);
    }

    /// <summary>只改显示字段也替换写入资格；真实协议回调只执行一次，后继写入继续使用原业务处理器。</summary>
    [Test]
    public async Task PresentationChangesRetirePendingWriteAndPreserveItsHandler()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        await using var server = new UaServer();
        var node = AddVariable(server.AddressSpace, new(UaVariant.FromInt32(7)), options: new()
        {
            AccessLevel = AccessLevelType.CurrentRead | AccessLevelType.CurrentWrite,
            ValueWriterAsync = async (_, token) =>
            {
                Interlocked.Increment(ref calls);
                entered.TrySetResult();
                return await release.Task.WaitAsync(token);
            }
        });
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var request = new WriteRequest
        {
            NodesToWrite = new[] { new WriteValue { NodeId = Signal,
            AttributeId = UaAttributeIds.Value, Value = new(UaVariant.FromInt32(8)) } }
        };
        var pending = client.WriteAsync(request, timeout.Token).AsTask();
        try
        {
            await entered.Task.WaitAsync(timeout.Token);
            Assert.That(server.AddressSpace.UpdateMetadata(node, new() { DisplayName = new("Renamed") }), Is.EqualTo(UaStatusCodes.Good));
            release.TrySetResult(UaStatusCodes.Good);
            Assert.That((await pending).Results, Is.EqualTo(new[] { UaStatusCodes.BadInvalidState }));
            Assert.That(node.Read(UaAttributeIds.Value).Value!.Value.GetInt32(), Is.EqualTo(7));
            Assert.That(node.DisplayName, Is.EqualTo(new UaLocalizedText("Renamed")));
            Assert.That((await client.WriteAsync(request, timeout.Token)).Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
            Assert.That(node.Read(UaAttributeIds.Value).Value!.Value.GetInt32(), Is.EqualTo(8));
            Assert.That(calls, Is.EqualTo(2));
        }
        finally { release.TrySetResult(UaStatusCodes.BadRequestCancelledByClient); }
    }

    /// <summary>三类声明与副本一起提交，客户端掩码保持关闭，返回数组不借用调用者输入。</summary>
    [Test]
    public void DeclarationAndValueCommitTogetherAndOwnTheirArrays()
    {
        var space = CreateSpace();
        var node = AddVariable(space, new(default(UaVariant)), UaNodeIds.BaseDataType, UaValueRanks.Any);
        var dimensions = new uint[] { 3 };
        var values = new[] { 2, 4, 6 };
        var update = new UaNodeMetadataUpdate
        {
            BrowseName = new(1, "Configured"),
            DisplayName = new("新显示名", "zh-CN"),
            Description = new("新说明", "zh-CN"),
            DataType = UaNodeIds.Int32,
            ValueRank = UaValueRanks.OneDimension,
            ArrayDimensions = dimensions,
            AccessLevel = AccessLevelType.CurrentRead | AccessLevelType.CurrentWrite,
            UserAccessLevel = AccessLevelType.CurrentRead
        };
        var expected = new UaDataValue(new UaVariant(UaBuiltInType.Int32, values, true), UaStatusCodes.Uncertain,
            CertificateFixture.Now.UtcDateTime, CertificateFixture.Now.UtcDateTime, 3, 4);
        Assert.That(space.UpdateMetadata(node, update, expected), Is.EqualTo(UaStatusCodes.Good));
        dimensions[0] = 1;
        values[0] = 99;
        Assert.That(space.TryGetNode(Signal, out var current), Is.True);
        Assert.That(current, Is.SameAs(node));
        Assert.That(node.BrowseName, Is.EqualTo(update.BrowseName));
        Assert.That(node.DisplayName, Is.EqualTo(update.DisplayName));
        Assert.That(node.DataType, Is.EqualTo(UaNodeIds.Int32));
        Assert.That(node.ValueRank, Is.EqualTo(UaValueRanks.OneDimension));
        Assert.That(node.Read(UaAttributeIds.Description).Value!.Value.Value, Is.EqualTo(update.Description));
        Assert.That(node.Read(UaAttributeIds.ArrayDimensions).Value!.Value.Value, Is.EqualTo(new uint[] { 3 }));
        var actual = node.Read(UaAttributeIds.Value);
        Assert.That(actual.Value!.Value.Value, Is.EqualTo(new[] { 2, 4, 6 }));
        Assert.That(actual.StatusCode, Is.EqualTo(expected.StatusCode));
        Assert.That(actual.SourceTimestamp, Is.EqualTo(expected.SourceTimestamp));
        Assert.That(actual.ServerTimestamp, Is.EqualTo(expected.ServerTimestamp));
        Assert.That(actual.SourcePicoseconds, Is.EqualTo(expected.SourcePicoseconds));
        Assert.That(actual.ServerPicoseconds, Is.EqualTo(expected.ServerPicoseconds));
        Assert.That(node.Read(UaAttributeIds.WriteMask).Value!.Value.GetUInt32(), Is.Zero);
        Assert.That(node.Read(UaAttributeIds.UserWriteMask).Value!.Value.GetUInt32(), Is.Zero);
        Assert.That(node.Write(new(new UaVariant(UaBuiltInType.Int32, new[] { 1 }, true)), DateTime.UtcNow),
            Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
    }

    /// <summary>任一非法声明、正文或时标均不能先发布已经合法的名称等其他字段。</summary>
    [TestCase("type", UaStatusCodes.BadTypeMismatch)]
    [TestCase("unknown-type", UaStatusCodes.BadTypeMismatch)]
    [TestCase("rank", UaStatusCodes.BadOutOfRange)]
    [TestCase("dimensions", UaStatusCodes.BadTypeMismatch)]
    [TestCase("current-value", UaStatusCodes.BadTypeMismatch)]
    [TestCase("name", UaStatusCodes.BadBrowseNameInvalid)]
    [TestCase("namespace", UaStatusCodes.BadBrowseNameInvalid)]
    [TestCase("access", UaStatusCodes.BadOutOfRange)]
    [TestCase("replacement", UaStatusCodes.BadTypeMismatch)]
    [TestCase("shape", UaStatusCodes.BadTypeMismatch)]
    [TestCase("picoseconds", UaStatusCodes.BadTypeMismatch)]
    public void InvalidInputPreservesEveryField(string scenario, uint expected)
    {
        var space = CreateSpace();
        var node = AddVariable(space, new(UaVariant.FromInt32(7)));
        var original = Capture(node);
        var version = space.ModelVersion;
        var stamp = space.ModelMutationStamp;
        var events = new List<UaModelChangeSet>();
        space.ModelChanged += events.Add;
        var update = new UaNodeMetadataUpdate { DisplayName = new("Must not commit") };
        UaDataValue? value = null;
        switch (scenario)
        {
            case "type": update = update with { DataType = UaNodeIds.String }; break;
            case "unknown-type": update = update with { DataType = new("missing-type", 1) }; break;
            case "rank": update = update with { ValueRank = UaValueRanks.ScalarOrOneDimension - 1 }; break;
            case "dimensions": update = update with { ArrayDimensions = new uint[] { 1 } }; break;
            case "current-value": update = update with { ValueRank = UaValueRanks.OneDimension }; break;
            case "name": update = update with { BrowseName = new(1, "") }; break;
            case "namespace": update = update with { BrowseName = new(ushort.MaxValue, "Name") }; break;
            case "access": update = update with { AccessLevel = (AccessLevelType)byte.MaxValue }; break;
            case "replacement": value = new(new UaVariant(UaBuiltInType.String, "Wrong")); break;
            case "shape": value = new(new UaVariant(UaBuiltInType.Int32, new[] { 1, 2 }, true, new[] { 3 })); break;
            case "picoseconds": value = new(UaVariant.FromInt32(9), SourcePicoseconds: 1); break;
            default: Assert.Fail("Unknown scenario."); break;
        }
        Assert.That(space.UpdateMetadata(node, update, value), Is.EqualTo(expected));
        Assert.That(Capture(node), Is.EqualTo(original));
        Assert.That(space.ModelVersion, Is.EqualTo(version));
        Assert.That(space.ModelMutationStamp, Is.EqualTo(stamp));
        Assert.That(events, Is.Empty);
        Assert.That(space.UpdateMetadata(node, new() { DisplayName = new("Valid") }), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(node.DisplayName, Is.EqualTo(new UaLocalizedText("Valid")));
    }

    /// <summary>清除维度和说明与未提供更新分别处理，未变化的请求不推进模型版本。</summary>
    [Test]
    public void EmptyFieldsClearAndOmittedFieldsPreserve()
    {
        var space = CreateSpace();
        var node = AddVariable(space, new(new UaVariant(UaBuiltInType.Int32, new[] { 7 }, true)),
            rank: UaValueRanks.OneDimension, options: new() { ArrayDimensions = new uint[] { 4 }, Description = new("Before") });
        var before = space.ModelVersion;
        Assert.That(space.UpdateMetadata(node, new()), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(space.ModelVersion, Is.EqualTo(before));
        Assert.That(space.UpdateMetadata(node, new() { ArrayDimensions = Array.Empty<uint>(), Description = default(UaLocalizedText) }),
            Is.EqualTo(UaStatusCodes.Good));
        Assert.That(node.Read(UaAttributeIds.ArrayDimensions).Value!.Value.Value, Is.Empty);
        Assert.That(node.Read(UaAttributeIds.Description).Value!.Value.Value, Is.EqualTo(default(UaLocalizedText)));
        Assert.That(node.Read(UaAttributeIds.Value).Value!.Value.Value, Is.EqualTo(new[] { 7 }));
        Assert.That(space.ModelVersion, Is.EqualTo(before + 1));
        Assert.That(space.UpdateMetadata(node, new() { ArrayDimensions = Array.Empty<uint>(), Description = default(UaLocalizedText) }),
            Is.EqualTo(UaStatusCodes.Good));
        Assert.That(space.ModelVersion, Is.EqualTo(before + 1));
    }

    /// <summary>过期句柄及另一实例的同编号句柄均拒绝，原位入口不按NodeId偷偷重绑定。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void RemovedReplacedAndForeignNodesCannotChangeTheCurrentNode(bool replace)
    {
        var space = CreateSpace();
        var original = AddVariable(space, new(UaVariant.FromInt32(7)));
        var foreign = AddVariable(CreateSpace(), new(UaVariant.FromInt32(8)));
        Assert.That(space.UpdateMetadata(foreign, new() { DisplayName = new("Foreign") }), Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        Assert.That(original.DisplayName, Is.EqualTo(new UaLocalizedText("Signal")));
        space.ApplyUpdate(new(removedNodes: new[] { Signal }));
        UaNode? replacement = replace ? AddVariable(space, new(UaVariant.FromInt32(90))) : null;
        var version = space.ModelVersion;
        Assert.That(space.UpdateMetadata(original, new() { DisplayName = new("Stale"), DataType = UaNodeIds.String },
            new(new UaVariant(UaBuiltInType.String, "Stale"))), Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        Assert.That(original.Read(UaAttributeIds.Value).StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        Assert.That(space.ModelVersion, Is.EqualTo(version));
        if (replacement != null)
        {
            Assert.That(replacement.DisplayName, Is.EqualTo(new UaLocalizedText("Signal")));
            Assert.That(replacement.Read(UaAttributeIds.Value).Value!.Value.GetInt32(), Is.EqualTo(90));
        }
    }

    /// <summary>错误节点类别不能接收变量声明或访问位，普通对象名称仍可原位更新。</summary>
    [Test]
    public void NodeClassLimitsAreKept()
    {
        var space = CreateSpace();
        var node = new UaNode(Object, NodeClass.Object, new(1, "Object"), new("Object"));
        space.AddNode(node);
        Assert.That(space.UpdateMetadata(node, new() { DataType = UaNodeIds.Int32, DisplayName = new("Wrong") }),
            Is.EqualTo(UaStatusCodes.BadAttributeIdInvalid));
        Assert.That(space.UpdateMetadata(node, new() { AccessLevel = AccessLevelType.CurrentRead }),
            Is.EqualTo(UaStatusCodes.BadAttributeIdInvalid));
        Assert.That(node.DisplayName, Is.EqualTo(new UaLocalizedText("Object")));
        Assert.That(space.UpdateMetadata(node, new() { BrowseName = new(1, "Renamed"), DisplayName = new("Name") }),
            Is.EqualTo(UaStatusCodes.Good));
        Assert.That(node.BrowseName, Is.EqualTo(new UaQualifiedName(1, "Renamed")));
    }

    /// <summary>类型收紧必须兼容现有实例和父声明，合法声明改变才推进模型、版本属性与缓存签名。</summary>
    [Test]
    public void VariableTypeDependentsAndModelVersionsUseExistingValidation()
    {
        var space = CreateSpace();
        var type = new UaNode(VariableType, NodeClass.VariableType, new(1, "Type"), new("Type"),
            UaNodeIds.Number, valueRank: UaValueRanks.Scalar);
        space.AddNode(type);
        space.AddReference(UaNodeIds.BaseDataVariableType, UaNodeIds.HasSubtype, VariableType);
        var node = AddVariable(space, new(UaVariant.FromInt32(7)), typeDefinition: VariableType);
        var versionProperty = new UaNode(Version, NodeClass.Variable, new(0, "NodeVersion"), new("NodeVersion"),
            UaNodeIds.String, new(new UaVariant(UaBuiltInType.String, "1")), typeDefinition: UaNodeIds.PropertyType);
        space.AddNode(versionProperty);
        space.AddReference(Signal, UaNodeIds.HasProperty, Version);
        var initialVersion = ulong.Parse((string)versionProperty.Read(UaAttributeIds.Value).Value!.Value.Value!, System.Globalization.CultureInfo.InvariantCulture);
        var before = space.DurableModelSignature(UaEncodingLimits.Default);
        var version = space.ModelVersion;
        var events = new List<UaModelChangeSet>();
        space.ModelChanged += events.Add;
        Assert.That(space.UpdateMetadata(type, new() { DataType = UaNodeIds.Double }), Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(type.DataType, Is.EqualTo(UaNodeIds.Number));
        Assert.That(space.ModelVersion, Is.EqualTo(version));
        Assert.That(space.UpdateMetadata(node, new() { DataType = UaNodeIds.String }, new(new UaVariant(UaBuiltInType.String, "Wrong"))),
            Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(space.UpdateMetadata(node, new() { DataType = UaNodeIds.Number }, new(UaVariant.FromDouble(4.5))),
            Is.EqualTo(UaStatusCodes.Good));
        Assert.That(events, Has.Count.EqualTo(1));
        Assert.That(events[0].Changes, Is.EqualTo(new[] { new UaModelChange(Signal, VariableType, ModelChangeStructureVerbMask.DataTypeChanged) }));
        Assert.That(versionProperty.Read(UaAttributeIds.Value).Value!.Value.Value,
            Is.EqualTo((initialVersion + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)));
        Assert.That(space.DurableModelSignature(UaEncodingLimits.Default), Is.Not.EqualTo(before));
    }

    /// <summary>取消发生在提交前时保持完整旧快照，同一实例仍能执行后续合法更新。</summary>
    [Test]
    public void CanceledUpdatePreservesOriginalState()
    {
        var space = CreateSpace();
        var node = AddVariable(space, new(UaVariant.FromInt32(7)));
        var before = Capture(node);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => space.UpdateMetadata(node, new() { DisplayName = new("Canceled") },
            new(UaVariant.FromInt32(9)), cancellation.Token));
        Assert.That(Capture(node), Is.EqualTo(before));
        Assert.That(space.UpdateMetadata(node, new(), new(UaVariant.FromInt32(10))), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(node.Read(UaAttributeIds.Value).Value!.Value.GetInt32(), Is.EqualTo(10));
    }

    /// <summary>外部实时供值不能被缓存提交冒充原子更新，拒绝时不执行用户回调或更改声明。</summary>
    [Test]
    public void DynamicValueReadersKeepTheirDeclarationOwnership()
    {
        var space = CreateSpace();
        var calls = 0;
        var node = AddVariable(space, new(UaVariant.FromInt32(7)), options: new()
        {
            ValueReader = () =>
        {
            calls++;
            return new(UaVariant.FromInt32(8));
        }
        });
        Assert.That(space.UpdateMetadata(node, new() { DataType = UaNodeIds.String, DisplayName = new("Wrong") },
            new(new UaVariant(UaBuiltInType.String, "Wrong"))), Is.EqualTo(UaStatusCodes.BadNotSupported));
        Assert.That(node.DataType, Is.EqualTo(UaNodeIds.Int32));
        Assert.That(node.DisplayName, Is.EqualTo(new UaLocalizedText("Signal")));
        Assert.That(calls, Is.Zero);
        Assert.That(space.UpdateMetadata(node, new() { DisplayName = new("Live"), AccessLevel = AccessLevelType.CurrentRead }),
            Is.EqualTo(UaStatusCodes.Good));
        Assert.That(node.Read(UaAttributeIds.Value).Value!.Value.GetInt32(), Is.EqualTo(8));
        Assert.That(calls, Is.EqualTo(1));
    }

    /// <summary>并发替换和旧句柄更新共享模型边界；替换完成后的新实例不会被旧操作改写。</summary>
    [Test]
    public async Task ConcurrentReplacementCannotRebindStaleUpdates()
    {
        var space = CreateSpace();
        var original = AddVariable(space, new(UaVariant.FromInt32(7)));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var entered = new ManualResetEventSlim();
        var pending = Task.Run(() =>
        {
            entered.Set();
            while (!original.IsDeleted)
            {
                timeout.Token.ThrowIfCancellationRequested();
                var status = space.UpdateMetadata(original, new() { DisplayName = new("Original updated") });
                Assert.That(status, Is.EqualTo(UaStatusCodes.Good).Or.EqualTo(UaStatusCodes.BadNodeIdUnknown));
                Thread.Yield();
            }
        }, timeout.Token);
        Assert.That(entered.Wait(TimeSpan.FromSeconds(3)), Is.True);
        var replacement = new UaNode(Signal, NodeClass.Variable, new(1, "New"), new("New"), UaNodeIds.Int32, new(UaVariant.FromInt32(90)));
        space.ApplyUpdate(new(addedNodes: new[] { replacement }, removedNodes: new[] { Signal }));
        await pending.WaitAsync(timeout.Token);
        Assert.That(space.UpdateMetadata(original, new() { DisplayName = new("Late") }, new(UaVariant.FromInt32(99))),
            Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        Assert.That(replacement.DisplayName, Is.EqualTo(new UaLocalizedText("New")));
        Assert.That(replacement.Read(UaAttributeIds.Value).Value!.Value.GetInt32(), Is.EqualTo(90));
    }

    /// <summary>真实监控项跨类型、秩及名称变化持续交付，同时客户端元数据写仍按原掩码拒绝。</summary>
    [Test]
    public async Task TcpSubscriptionsSurviveInitialTypeAndRankChanges()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var node = AddVariable(server.AddressSpace, new(default(UaVariant)), UaNodeIds.BaseDataType, UaValueRanks.Any);
        server.AddressSpace.AddReference(UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, Signal);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var subscription = (await client.CreateSubscriptionAsync(new()
        {
            RequestedPublishingInterval = 10,
            RequestedMaxKeepAliveCount = 1,
            RequestedLifetimeCount = 300,
            PublishingEnabled = true
        }, timeout.Token)).SubscriptionId;
        var monitored = await client.CreateMonitoredItemsAsync(new()
        {
            SubscriptionId = subscription,
            TimestampsToReturn = TimestampsToReturn.Both,
            ItemsToCreate = new[] {
                Monitor(UaAttributeIds.Value, ValueHandle), Monitor(UaAttributeIds.DataType, TypeHandle),
                Monitor(UaAttributeIds.DisplayName, NameHandle) }
        }, timeout.Token);
        Assert.That(monitored.Results!.Select(static item => item.StatusCode), Is.All.EqualTo(UaStatusCodes.Good));
        var ids = monitored.Results!.Select(static item => item.MonitoredItemId).ToArray();
        _ = await Publish(client, server, clock, subscription, timeout.Token);
        Assert.That(server.AddressSpace.UpdateMetadata(node, new()
        {
            DataType = UaNodeIds.Double,
            ValueRank = UaValueRanks.Scalar,
            BrowseName = new(1, "Measured"),
            DisplayName = new("Measurement"),
            Description = new("First valid value")
        },
            new(UaVariant.FromDouble(12.5))), Is.EqualTo(UaStatusCodes.Good));
        var scalar = await Publish(client, server, clock, subscription, timeout.Token);
        Assert.That(scalar[ValueHandle].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(scalar[ValueHandle].Value!.Value.GetDouble(), Is.EqualTo(12.5));
        Assert.That(scalar[TypeHandle].Value!.Value.Value, Is.EqualTo(UaNodeIds.Double));
        Assert.That(scalar[NameHandle].Value!.Value.Value, Is.EqualTo(new UaLocalizedText("Measurement")));
        Assert.That(server.AddressSpace.UpdateMetadata(node, new()
        {
            DataType = UaNodeIds.Int32,
            ValueRank = UaValueRanks.OneDimension,
            ArrayDimensions = new uint[] { 4 },
            DisplayName = new("Array")
        },
            new(new UaVariant(UaBuiltInType.Int32, new[] { 2, 3, 4 }, true))), Is.EqualTo(UaStatusCodes.Good));
        var array = await Publish(client, server, clock, subscription, timeout.Token);
        Assert.That(array[ValueHandle].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(array[ValueHandle].Value!.Value.Type, Is.EqualTo(UaBuiltInType.Int32));
        Assert.That(array[ValueHandle].Value!.Value.Value, Is.EqualTo(new[] { 2, 3, 4 }));
        Assert.That(array[TypeHandle].Value!.Value.Value, Is.EqualTo(UaNodeIds.Int32));
        Assert.That(array[NameHandle].Value!.Value.Value, Is.EqualTo(new UaLocalizedText("Array")));
        var result = await client.ReadAsync(new()
        {
            NodesToRead = new[] {
            new ReadValueId { NodeId = Signal, AttributeId = UaAttributeIds.Description },
            new ReadValueId { NodeId = Signal, AttributeId = UaAttributeIds.ArrayDimensions },
            new ReadValueId { NodeId = Signal, AttributeId = UaAttributeIds.WriteMask } }
        }, timeout.Token);
        Assert.That(result.Results!.Select(static item => item.StatusCode), Is.All.EqualTo(UaStatusCodes.Good));
        Assert.That(result.Results![0].Value!.Value.Value, Is.EqualTo(new UaLocalizedText("First valid value")));
        Assert.That(result.Results[1].Value!.Value.Value, Is.EqualTo(new uint[] { 4 }));
        Assert.That(result.Results[2].Value!.Value.GetUInt32(), Is.Zero);
        var write = await client.WriteAsync(new()
        {
            NodesToWrite = new[] { new WriteValue { NodeId = Signal,
            AttributeId = UaAttributeIds.DisplayName, Value = new(new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText("Client"))) } }
        }, timeout.Token);
        Assert.That(write.Results, Is.EqualTo(new[] { UaStatusCodes.BadNotWritable }));
        Assert.That(node.DisplayName, Is.EqualTo(new UaLocalizedText("Array")));
        var mode = await client.SetMonitoringModeAsync(new()
        {
            SubscriptionId = subscription,
            MonitoredItemIds = ids,
            MonitoringMode = MonitoringMode.Reporting
        }, timeout.Token);
        Assert.That(mode.Results, Is.All.EqualTo(UaStatusCodes.Good));
        var browse = await client.BrowseAsync(new()
        {
            NodesToBrowse = new[] { new BrowseDescription {
            NodeId = UaNodeIds.ObjectsFolder, ReferenceTypeId = UaNodeIds.Organizes, BrowseDirection = BrowseDirection.Forward,
            ResultMask = UaBrowseResultMasks.All } }
        }, timeout.Token);
        Assert.That(browse.Results!.Single().References!.Single(item => item.NodeId.NodeId == Signal).BrowseName,
            Is.EqualTo(new UaQualifiedName(1, "Measured")));
    }

    /// <summary>原位声明修改使等待中的业务写失去旧快照资格，回调不被重放且新声明和值保留。</summary>
    [Test]
    public async Task PendingBusinessWriteCannotOverwriteTheNewDeclaration()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        await using var server = new UaServer();
        var node = AddVariable(server.AddressSpace, new(UaVariant.FromInt32(7)), options: new()
        {
            AccessLevel = AccessLevelType.CurrentRead | AccessLevelType.CurrentWrite,
            ValueWriterAsync = async (_, token) =>
            {
                Interlocked.Increment(ref calls);
                entered.TrySetResult();
                return await release.Task.WaitAsync(token);
            }
        });
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var pending = client.WriteAsync(new()
        {
            NodesToWrite = new[] { new WriteValue {
            NodeId = Signal, AttributeId = UaAttributeIds.Value, Value = new(UaVariant.FromInt32(8)) } }
        }, timeout.Token).AsTask();
        try
        {
            await entered.Task.WaitAsync(timeout.Token);
            Assert.That(server.AddressSpace.UpdateMetadata(node, new() { DataType = UaNodeIds.String },
                new(new UaVariant(UaBuiltInType.String, "New declaration"))), Is.EqualTo(UaStatusCodes.Good));
            release.TrySetResult(UaStatusCodes.Good);
            Assert.That((await pending).Results, Is.EqualTo(new[] { UaStatusCodes.BadInvalidState }));
            var read = await client.ReadAsync(new()
            {
                NodesToRead = new[] { new ReadValueId {
                NodeId = Signal, AttributeId = UaAttributeIds.Value } }
            }, timeout.Token);
            Assert.That(read.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
            Assert.That(read.Results!.Single().Value!.Value.Value, Is.EqualTo("New declaration"));
            Assert.That(node.DataType, Is.EqualTo(UaNodeIds.String));
            Assert.That(calls, Is.EqualTo(1));
        }
        finally
        {
            release.TrySetResult(UaStatusCodes.BadRequestCancelledByClient);
        }
    }

    /// <summary>候选复用完整标准目录，使类型验证与实际服务端一致。</summary>
    private static UaAddressSpace CreateSpace() => new("urn:tests:metadata-update");

    /// <summary>每例安装单个业务变量并保留实例，用它检查精确所有权。</summary>
    private static UaNode AddVariable(UaAddressSpace space, UaDataValue value, UaNodeId? dataType = null,
        int rank = UaValueRanks.Scalar, UaNodeOptions? options = null, UaNodeId typeDefinition = default)
    {
        var node = new UaNode(Signal, NodeClass.Variable, new(1, "Signal"), new("Signal"), dataType ?? UaNodeIds.Int32,
            value, valueRank: rank, typeDefinition: typeDefinition.IsNull ? UaNodeIds.BaseDataVariableType : typeDefinition, options: options);
        space.AddNode(node);
        return node;
    }

    /// <summary>失败前后逐属性比较包含正文与全部被更新字段，不只观察单个返回码。</summary>
    private static UaDataValue[] Capture(UaNode node) => new[] { node.Read(UaAttributeIds.BrowseName), node.Read(UaAttributeIds.DisplayName),
        node.Read(UaAttributeIds.Description), node.Read(UaAttributeIds.DataType), node.Read(UaAttributeIds.ValueRank),
        node.Read(UaAttributeIds.ArrayDimensions), node.Read(UaAttributeIds.AccessLevel), node.Read(UaAttributeIds.UserAccessLevel),
        node.Read(UaAttributeIds.Value) };

    /// <summary>每个监控项沿用默认状态和值过滤，并保留足够队列检查连续更新。</summary>
    private static MonitoredItemCreateRequest Monitor(uint attribute, uint handle) => new()
    {
        ItemToMonitor = new()
        {
            NodeId = Signal,
            AttributeId = attribute
        },
        MonitoringMode = MonitoringMode.Reporting,
        RequestedParameters = new()
        {
            ClientHandle = handle,
            QueueSize = 4,
            SamplingInterval = 10,
            DiscardOldest = true
        }
    };

    /// <summary>通过实例时钟触发真实服务采样，再从线上Publish响应提取各原监控句柄。</summary>
    private static async Task<Dictionary<uint, UaDataValue>> Publish(UaClient client, UaServer server, HandshakeClock clock,
        uint subscription, CancellationToken cancellationToken)
    {
        clock.Advance(TimeSpan.FromMilliseconds(20));
        server.Subscriptions.ProcessDueWork();
        var response = await client.PublishAsync(new(), cancellationToken);
        Assert.That(response.SubscriptionId, Is.EqualTo(subscription));
        var body = UaMessageEncoding.DecodeExtension(response.NotificationMessage.NotificationData!.Single());
        Assert.That(body, Is.TypeOf<DataChangeNotification>());
        return ((DataChangeNotification)body!).MonitoredItems!.ToDictionary(static item => item.ClientHandle, static item => item.Value);
    }
}
