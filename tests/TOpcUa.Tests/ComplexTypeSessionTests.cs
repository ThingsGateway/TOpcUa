using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 经真实会话服务验证模型缓存的代次、独立所有权和释放边界。
/// </summary>
public sealed class ComplexTypeSessionTests
{
    /// <summary>
    /// 两代布局共用业务身份，以便检出旧描述器仍被复用的错误。
    /// </summary>
    private static readonly UaNodeId TypeId = new("SessionModel", 1), EncodingId = new("SessionModel.Binary", 1);

    /// <summary>
    /// 重复打开不改变有效缓存；真正关闭并重建后必须发现同身份的新布局。
    /// </summary>
    [Test]
    public async Task ReopenedSessionDiscoversChangedLayoutAndRejectsRetiredValues()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await using var server = new UaServer();
        AddModel(server, UaNodeIds.Int32);
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        using var loader = new UaComplexTypeLoader(client);
        await client.OpenSessionAsync(timeout.Token);
        var first = await loader.LoadAsync(TypeId, timeout.Token);
        var original = new UaStructureValue(first) { ["Number"] = int.MaxValue };
        Assert.That(loader.Registry.Encode(original).Body, Is.EqualTo(new byte[] { 255, 255, 255, 127 }));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await client.OpenSessionAsync(timeout.Token));
        Assert.That(await loader.LoadAsync(TypeId, timeout.Token), Is.SameAs(first));
        await CloseSessionAsync(client, timeout.Token);
        Assert.That(loader.Registry.GetDescriptors(), Is.Empty);
        Assert.Throws<InvalidOperationException>(() => loader.ExportNodeSet());
        Assert.That(server.AddressSpace.DeleteNode(new DeleteNodesItem { NodeId = TypeId, DeleteTargetReferences = true }),
            Is.EqualTo(UaStatusCodes.Good));
        AddModel(server, UaNodeIds.Int64);
        await client.OpenSessionAsync(timeout.Token);
        var second = await loader.LoadAsync(TypeId, timeout.Token);
        Assert.That(second, Is.Not.SameAs(first));
        Assert.That(second.Fields.Single().DataTypeId, Is.EqualTo(UaNodeIds.Int64));
        Assert.That(second.NamespaceUri, Is.EqualTo(server.ApplicationUri));
        Assert.That(Assert.Throws<UaException>(() => loader.Registry.Encode(original))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        var updated = new UaStructureValue(second) { ["Number"] = long.MaxValue };
        var encoded = loader.Registry.Encode(updated);
        Assert.That(encoded.EncodingId, Is.EqualTo(EncodingId));
        Assert.That(encoded.Body, Is.EqualTo(new byte[] { 255, 255, 255, 255, 255, 255, 255, 127 }));
        Assert.That(loader.Registry.Decode(encoded)!["Number"], Is.EqualTo(long.MaxValue));
    }

    /// <summary>
    /// 同服务器上的客户端目录互不影响，同客户端的所有订阅者都随实际关闭失效。
    /// </summary>
    [Test]
    public async Task SessionInvalidationReachesEveryOwnedLoaderWithoutCrossingClients()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await using var server = new UaServer();
        AddModel(server, UaNodeIds.Int32);
        await server.StartAsync(endpoint, timeout.Token);
        await using var firstClient = new UaClient();
        await using var secondClient = new UaClient();
        await firstClient.ConnectAsync(endpoint, timeout.Token);
        await secondClient.ConnectAsync(endpoint, timeout.Token);
        await firstClient.OpenSessionAsync(timeout.Token);
        await secondClient.OpenSessionAsync(timeout.Token);
        using var first = new UaComplexTypeLoader(firstClient);
        using var sibling = new UaComplexTypeLoader(firstClient);
        using var independent = new UaComplexTypeLoader(secondClient);
        await first.LoadAsync(TypeId, timeout.Token);
        await sibling.LoadAsync(TypeId, timeout.Token);
        var retained = await independent.LoadAsync(TypeId, timeout.Token);
        await CloseSessionAsync(firstClient, timeout.Token);
        Assert.That(first.Registry.GetDescriptors(), Is.Empty);
        Assert.That(sibling.Registry.GetDescriptors(), Is.Empty);
        Assert.That(await independent.LoadAsync(TypeId, timeout.Token), Is.SameAs(retained));
        Assert.That(independent.Registry.GetDescriptors(), Has.Count.EqualTo(1));
        Assert.That(independent.Registry.Encode(new UaStructureValue(retained) { ["Number"] = int.MinValue }).Body,
            Is.EqualTo(new byte[] { 0, 0, 0, 128 }));
        await CloseSessionAsync(secondClient, timeout.Token);
        Assert.That(independent.Registry.GetDescriptors(), Is.Empty);
    }

    /// <summary>
    /// 装载器释放后不再拥有共享注册表，后续会话切换不能删除调用方新注册的模型。
    /// </summary>
    [Test]
    public async Task DisposedLoaderStopsReceivingSessionChanges()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await using var server = new UaServer();
        AddModel(server, UaNodeIds.Int32);
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var registry = new UaComplexTypeRegistry();
        using var loader = new UaComplexTypeLoader(client, registry);
        var discovered = await loader.LoadAsync(TypeId, timeout.Token);
        loader.Dispose();
        Assert.That(registry.GetDescriptors(), Is.Empty);
        registry.Register(new[] { discovered });
        await CloseSessionAsync(client, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        Assert.That(registry.GetDescriptors().Single(), Is.SameAs(discovered));
        Assert.That(registry.Encode(new UaStructureValue(discovered) { ["Number"] = int.MaxValue }).Body,
            Is.EqualTo(new byte[] { 255, 255, 255, 127 }));
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await loader.LoadAsync(TypeId, timeout.Token));
    }

    /// <summary>
    /// 关闭 Foundation 客户端时，即使没有显式发送 CloseSession，也立即退役模型索引。
    /// </summary>
    [Test]
    public async Task ClientDisposalInvalidatesTheRemainingLoader()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await using var server = new UaServer();
        AddModel(server, UaNodeIds.Int32);
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        using var loader = new UaComplexTypeLoader(client);
        await loader.LoadAsync(TypeId, timeout.Token);
        await client.DisposeAsync();
        Assert.That(client.AuthenticationToken.IsNull, Is.True);
        Assert.That(loader.Registry.GetDescriptors(), Is.Empty);
        Assert.Throws<InvalidOperationException>(() => loader.ExportBinaryModel());
    }

    /// <summary>
    /// 服务端到期故障同步清除已缓存模型，同一通道的新会话可以重新执行发现。
    /// </summary>
    [Test]
    public async Task ExpiredSessionRetiresCachedModelsBeforeReturningTheFault()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        AddModel(server, UaNodeIds.Int32);
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        using var loader = new UaComplexTypeLoader(client);
        var first = await loader.LoadAsync(TypeId, timeout.Token);
        clock.Advance(TimeSpan.FromMilliseconds(60000));
        var fault = await Assert.ThrowsAsync<UaException>(async () => await client.ReadAsync(new ReadRequest
        {
            NodesToRead = new[] { new ReadValueId { NodeId = TypeId, AttributeId = UaAttributeIds.BrowseName } }
        }, timeout.Token));
        Assert.That(fault!.StatusCode, Is.EqualTo(UaStatusCodes.BadSessionClosed));
        Assert.That(loader.Registry.GetDescriptors(), Is.Empty);
        await client.OpenSessionAsync(timeout.Token);
        var second = await loader.LoadAsync(TypeId, timeout.Token);
        Assert.That(second, Is.Not.SameAs(first));
        Assert.That(second.Fields.Single().DataTypeId, Is.EqualTo(UaNodeIds.Int32));
    }

    /// <summary>
    /// 安装标准可发现的结构节点；编码对象在两代布局之间保持同一业务身份。
    /// </summary>
    private static void AddModel(UaServer server, UaNodeId fieldType)
    {
        server.AddressSpace.AddNode(new UaNode(TypeId, NodeClass.DataType, new UaQualifiedName(1, "SessionModel"),
            new UaLocalizedText("SessionModel"), dataTypeDefinition: new StructureDefinition
            {
                DefaultEncodingId = EncodingId,
                BaseDataType = UaNodeIds.Structure,
                StructureType = StructureType.Structure,
                Fields = new[] { new StructureField { Name = "Number", DataType = fieldType, ValueRank = UaValueRanks.Scalar } }
            }));
        if (!server.AddressSpace.TryGetNode(EncodingId, out _))
        {
            server.AddressSpace.AddNode(new UaNode(EncodingId, NodeClass.Object, new UaQualifiedName(0, "Default Binary"),
                new UaLocalizedText("Default Binary")));
        }
        server.AddressSpace.AddReference(UaNodeIds.Structure, UaNodeIds.HasSubtype, TypeId);
        server.AddressSpace.AddReference(TypeId, UaNodeIds.HasEncoding, EncodingId);
    }

    /// <summary>
    /// 核对真实服务成功后才允许测试观察会话关闭带来的缓存失效。
    /// </summary>
    private static async Task CloseSessionAsync(UaClient client, CancellationToken cancellationToken)
    {
        var response = await client.CloseSessionAsync(new CloseSessionRequest { DeleteSubscriptions = true }, cancellationToken);
        Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(client.AuthenticationToken.IsNull, Is.True);
    }
}
