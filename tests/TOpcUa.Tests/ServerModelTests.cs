using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>验证标准服务器状态的生命周期、独占线正文、浏览关系及真实采样，不以常量节点存在代替运行行为。</summary>
public sealed class ServerModelTests
{
    /// <summary>未监听和关闭状态不能宣称健康；重复启动不能改写已成功监听的时间代次。</summary>
    [Test]
    public async Task StatusAndServiceLevelFollowTheActualListenerLifetime()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clock = new HandshakeClock();
        await using var server = new UaServer(timeProvider: clock);
        var status = server.ServerStatus;
        Assert.That(status.State, Is.EqualTo(ServerState.Shutdown));
        Assert.That(status.StartTime, Is.EqualTo(DateTime.MinValue));
        Assert.That(status.StartTime.Kind, Is.EqualTo(DateTimeKind.Utc));
        status.ServiceLevel = 73;
        Assert.That(status.ServiceLevel, Is.Zero);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        var started = clock.GetUtcNow().UtcDateTime;
        Assert.That(status.StartTime, Is.EqualTo(started));
        Assert.That(status.State, Is.EqualTo(ServerState.Running));
        Assert.That(status.ServiceLevel, Is.EqualTo(73));
        clock.Advance(TimeSpan.FromSeconds(2));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await server.StartAsync(endpoint, timeout.Token));
        Assert.That(status.StartTime, Is.EqualTo(started));
        Assert.That(status.Current.CurrentTime, Is.EqualTo(started.AddSeconds(2)));
        Assert.That(status.Current.State, Is.EqualTo(ServerState.Running));
        status.ServiceLevel = 0;
        Assert.That(Read(server, UaNodeIds.ServerServiceLevel).GetByte(), Is.Zero);
        status.ServiceLevel = byte.MaxValue;
        Assert.That(Read(server, UaNodeIds.ServerServiceLevel).GetByte(), Is.EqualTo(byte.MaxValue));
        await server.DisposeAsync();
        Assert.That(status.State, Is.EqualTo(ServerState.Shutdown));
        Assert.That(status.StartTime, Is.EqualTo(started));
        Assert.That(status.Current.State, Is.EqualTo(ServerState.Shutdown));
        Assert.That(Read(server, UaNodeIds.ServerServiceLevel).GetByte(), Is.Zero);
        Assert.That(Read(server, UaNodeIds.ServerStatusState).GetInt32(), Is.EqualTo((int)ServerState.Shutdown));
    }

    /// <summary>独立按OPC二进制顺序读取固定预期，响应对象和正文被修改后不能污染后继状态或构建信息。</summary>
    [Test]
    public async Task EncodedStatusAndBuildInfoHaveIndependentWireFieldsAndOwnedResponses()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clock = new HandshakeClock();
        var information = new UaServerInformation
        {
            ProductUri = "urn:model:product",
            ManufacturerName = "设备厂商",
            ProductName = "状态示例",
            SoftwareVersion = "2.3.4",
            BuildNumber = "build-57",
            BuildDate = new DateTime(2026, 11, 25, 8, 30, 0, DateTimeKind.Utc)
        };
        await using var server = new UaServer(timeProvider: clock) { Information = information };
        await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint(), timeout.Token);
        var started = clock.GetUtcNow().UtcDateTime;
        clock.Advance(TimeSpan.FromSeconds(3));
        var body = (UaExtensionObject)Read(server, UaNodeIds.ServerStatus).Value!;
        Assert.That(body.EncodingId, Is.EqualTo(UaNodeIds.ServerStatusDataTypeEncodingDefaultBinary));
        using (var reader = new BinaryReader(new MemoryStream(body.Body!, writable: false), Encoding.UTF8))
        {
            Assert.That(reader.ReadInt64(), Is.EqualTo(started.ToFileTimeUtc()));
            Assert.That(reader.ReadInt64(), Is.EqualTo(started.AddSeconds(3).ToFileTimeUtc()));
            Assert.That(reader.ReadInt32(), Is.EqualTo((int)ServerState.Running));
            AssertBuild(reader, information);
            Assert.That(reader.ReadUInt32(), Is.Zero);
            Assert.That(reader.ReadByte(), Is.Zero, "An empty LocalizedText has neither a locale nor a text field.");
            Assert.That(reader.BaseStream.Position, Is.EqualTo(reader.BaseStream.Length));
        }
        var build = (UaExtensionObject)Read(server, UaNodeIds.ServerStatusBuildInfo).Value!;
        Assert.That(build.EncodingId, Is.EqualTo(UaNodeIds.BuildInfoEncodingDefaultBinary));
        using (var reader = new BinaryReader(new MemoryStream(build.Body!, writable: false), Encoding.UTF8))
        {
            AssertBuild(reader, information);
            Assert.That(reader.BaseStream.Position, Is.EqualTo(reader.BaseStream.Length));
        }
        var first = server.ServerStatus.Current;
        first.State = ServerState.Failed;
        first.BuildInfo.ProductName = "changed-response";
        server.ServerStatus.BuildInfo.ManufacturerName = "changed-build";
        Array.Fill(body.Body!, byte.MaxValue); Array.Fill(build.Body!, byte.MaxValue);
        var next = (ServerStatusDataType)UaMessageEncoding.DecodeExtension((UaExtensionObject)Read(server, UaNodeIds.ServerStatus).Value!)!;
        Assert.That(next.State, Is.EqualTo(ServerState.Running));
        Assert.That(next.StartTime, Is.EqualTo(started));
        Assert.That(next.CurrentTime, Is.EqualTo(started.AddSeconds(3)));
        Assert.That(next.BuildInfo.ProductName, Is.EqualTo(information.ProductName));
        Assert.That(next.BuildInfo.ManufacturerName, Is.EqualTo(information.ManufacturerName));
        foreach (var field in new (UaNodeId Id, string Value)[] {
            (UaNodeIds.ServerStatusBuildInfoProductUri, information.ProductUri),
            (UaNodeIds.ServerStatusBuildInfoManufacturerName, information.ManufacturerName),
            (UaNodeIds.ServerStatusBuildInfoProductName, information.ProductName),
            (UaNodeIds.ServerStatusBuildInfoSoftwareVersion, information.SoftwareVersion),
            (UaNodeIds.ServerStatusBuildInfoBuildNumber, information.BuildNumber) })
        {
            var value = Read(server, field.Id); Assert.That(value.Type, Is.EqualTo(UaBuiltInType.String));
            Assert.That(value.Value, Is.EqualTo(field.Value));
        }
        Assert.That(Read(server, UaNodeIds.ServerStatusBuildInfoBuildDate).GetDateTime(), Is.EqualTo(information.BuildDate));
        Assert.That(Read(server, UaNodeIds.ServerStatusStartTime).GetDateTime(), Is.EqualTo(started));
        Assert.That(Read(server, UaNodeIds.ServerStatusCurrentTime).GetDateTime(), Is.EqualTo(next.CurrentTime));
        Assert.That(Read(server, UaNodeIds.ServerStatusSecondsTillShutdown).GetUInt32(), Is.Zero);
        Assert.That(Read(server, UaNodeIds.ServerStatusShutdownReason).Value, Is.EqualTo(default(UaLocalizedText)));
    }

    /// <summary>真实TCP必须能浏览父结构与嵌套构建信息、翻译完整路径，并拒绝覆盖状态与服务程度。</summary>
    [Test]
    public async Task StandardBrowsePathsTypesAndReadOnlyValuesWorkOverTcp()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = new UaServer(); var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient(); await client.ConnectAsync(endpoint, timeout.Token); await client.OpenSessionAsync(timeout.Token);
        var root = await Browse(client, UaNodeIds.Server, UaNodeIds.HasComponent, timeout.Token);
        var status = root.Single(item => item.NodeId.NodeId == UaNodeIds.ServerStatus);
        Assert.That(status.TypeDefinition.NodeId, Is.EqualTo(UaNodeIds.ServerStatusType));
        Assert.That(status.NodeClass, Is.EqualTo(NodeClass.Variable));
        var fields = await Browse(client, UaNodeIds.ServerStatus, UaNodeIds.HasComponent, timeout.Token);
        Assert.That(fields.Select(item => item.BrowseName.Name), Is.EquivalentTo(new[] {
            "StartTime", "CurrentTime", "State", "BuildInfo", "SecondsTillShutdown", "ShutdownReason" }));
        var build = fields.Single(item => item.BrowseName.Name == "BuildInfo");
        Assert.That(build.NodeId.NodeId, Is.EqualTo(UaNodeIds.ServerStatusBuildInfo));
        Assert.That(build.TypeDefinition.NodeId, Is.EqualTo(UaNodeIds.BuildInfoType));
        var nested = await Browse(client, build.NodeId.NodeId, UaNodeIds.HasComponent, timeout.Token);
        Assert.That(nested.Select(item => item.BrowseName.Name), Is.EquivalentTo(new[] {
            "ProductUri", "ManufacturerName", "ProductName", "SoftwareVersion", "BuildNumber", "BuildDate" }));
        var declarations = await Browse(client, UaNodeIds.ServerStatusType, UaNodeIds.HasComponent, timeout.Token);
        Assert.That(declarations.Select(item => item.BrowseName.Name), Is.EquivalentTo(fields.Select(item => item.BrowseName.Name)));
        Assert.That(declarations.Single(item => item.BrowseName.Name == "BuildInfo").NodeId.NodeId, Is.EqualTo(UaNodeIds.ServerStatusTypeBuildInfo));
        var declaredBuild = await Browse(client, UaNodeIds.BuildInfoType, UaNodeIds.HasComponent, timeout.Token);
        Assert.That(declaredBuild.Select(item => item.BrowseName.Name), Is.EquivalentTo(nested.Select(item => item.BrowseName.Name)));
        Assert.That(declaredBuild.Single(item => item.BrowseName.Name == "ProductName").NodeId.NodeId, Is.EqualTo(UaNodeIds.BuildInfoTypeProductName));
        var translated = await client.TranslateBrowsePathsToNodeIdsAsync(new TranslateBrowsePathsToNodeIdsRequest
        {
            BrowsePaths = new[] {
            new BrowsePath { StartingNode = UaNodeIds.RootFolder, RelativePath = new() { Elements = new[] {
                "Objects", "Server", "ServerStatus", "BuildInfo", "ProductName" }.Select(name => new RelativePathElement {
                    ReferenceTypeId = UaNodeIds.HierarchicalReferences, IncludeSubtypes = true, TargetName = new(0, name) }).ToArray() } } }
        }, timeout.Token);
        Assert.That(translated.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(translated.Results![0].Targets!.Single().TargetId.NodeId, Is.EqualTo(UaNodeIds.ServerStatusBuildInfoProductName));
        Assert.That(translated.Results[0].Targets![0].RemainingPathIndex, Is.EqualTo(uint.MaxValue));
        var ids = new[] { UaNodeIds.ServerStatus, UaNodeIds.ServerStatusState, UaNodeIds.ServerStatusStartTime,
            UaNodeIds.ServerStatusBuildInfo, UaNodeIds.ServerServiceLevel };
        var response = await client.ReadAsync(new ReadRequest
        {
            NodesToRead = ids.SelectMany(id => new[] {
            new ReadValueId { NodeId = id, AttributeId = UaAttributeIds.DataType },
            new ReadValueId { NodeId = id, AttributeId = UaAttributeIds.ValueRank },
            new ReadValueId { NodeId = id, AttributeId = UaAttributeIds.AccessLevel } }).ToArray()
        }, timeout.Token);
        var expected = new[] { UaNodeIds.ServerStatusDataType, UaNodeIds.ServerState, UaNodeIds.UtcTime, UaNodeIds.BuildInfo, UaNodeIds.Byte };
        for (var index = 0; index < ids.Length; index++)
        {
            Assert.That(response.Results![index * 3].StatusCode, Is.EqualTo(UaStatusCodes.Good));
            Assert.That(response.Results[index * 3].Value!.Value.Value, Is.EqualTo(expected[index]));
            Assert.That(response.Results[index * 3 + 1].Value!.Value.GetInt32(), Is.EqualTo(UaValueRanks.Scalar));
            Assert.That(response.Results[index * 3 + 2].Value!.Value.GetByte(), Is.EqualTo((byte)AccessLevelType.CurrentRead));
        }
        var written = await client.WriteAsync(new WriteRequest
        {
            NodesToWrite = ids.Select(id => new WriteValue
            {
                NodeId = id,
                AttributeId = UaAttributeIds.Value,
                Value = new(Read(server, id))
            }).ToArray()
        }, timeout.Token);
        Assert.That(written.Results, Is.All.EqualTo(UaStatusCodes.BadNotWritable));
        Assert.That(server.ServerStatus.State, Is.EqualTo(ServerState.Running));
        var read = await client.ReadAsync(new ReadRequest
        {
            NodesToRead = new[] { new ReadValueId {
            NodeId = UaNodeIds.ServerStatusBuildInfoProductName, AttributeId = UaAttributeIds.Value } }
        }, timeout.Token);
        Assert.That(read.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(read.Results![0].Value!.Value.Value, Is.EqualTo(server.Information.ProductName));
    }

    /// <summary>无效信息必须在绑定端口前被拒绝，不能发布Running或遗留半初始化的监听资源。</summary>
    [TestCase("null")]
    [TestCase("relative-uri")]
    [TestCase("empty-uri")]
    [TestCase("null-uri")]
    [TestCase("empty-name")]
    [TestCase("null-manufacturer")]
    [TestCase("null-version")]
    [TestCase("null-build")]
    [TestCase("unspecified-date")]
    [TestCase("local-date")]
    public async Task InvalidProductInformationCannotPublishAListener(string partition)
    {
        var information = new UaServerInformation();
        information = partition switch
        {
            "null" => null!,
            "relative-uri" => information with { ProductUri = "relative" },
            "empty-uri" => information with { ProductUri = " " },
            "null-uri" => information with { ProductUri = null! },
            "empty-name" => information with { ProductName = " " },
            "null-manufacturer" => information with { ManufacturerName = null! },
            "null-version" => information with { SoftwareVersion = null! },
            "null-build" => information with { BuildNumber = null! },
            _ => information with
            {
                BuildDate = DateTime.SpecifyKind(DateTime.UnixEpoch,
                partition == "local-date" ? DateTimeKind.Local : DateTimeKind.Unspecified)
            }
        };
        await using var server = new UaServer { Information = information };
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        Exception? error = partition == "null"
            ? await Assert.ThrowsAsync<ArgumentNullException>(async () => await server.StartAsync(endpoint))
            : await Assert.ThrowsAsync<ArgumentException>(async () => await server.StartAsync(endpoint));
        Assert.That(error, Is.Not.Null);
        Assert.That(server.Endpoint, Is.Null); Assert.That(server.Identity, Is.Null);
        Assert.That(server.ServerStatus.State, Is.EqualTo(ServerState.Shutdown));
        Assert.That(server.ServerStatus.StartTime, Is.EqualTo(DateTime.MinValue));
        using var listener = new TcpListener(IPAddress.Loopback, new Uri(endpoint).Port); listener.Start();
    }

    /// <summary>墙钟回拨只影响当前UTC观测，不重写已发布的启动时刻，也不改变确定的产品构建日期。</summary>
    [Test]
    public async Task WallClockCorrectionsDoNotRewriteStartTimeOrBuildDate()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clock = new AlarmRateClock(); await using var server = new UaServer(timeProvider: clock);
        await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint(), timeout.Token);
        Assert.That(server.ServerStatus.StartTime, Is.EqualTo(DateTime.UnixEpoch));
        clock.Advance(TimeSpan.FromMinutes(1)); clock.AdjustWallClock(TimeSpan.FromHours(-1));
        var current = server.ServerStatus.Current;
        Assert.That(current.CurrentTime, Is.EqualTo(DateTime.UnixEpoch.AddMinutes(-59)));
        Assert.That(current.StartTime, Is.EqualTo(DateTime.UnixEpoch));
        Assert.That(current.BuildInfo.BuildDate, Is.EqualTo(DateTime.UnixEpoch));
        Assert.That(Read(server, UaNodeIds.ServerStatusCurrentTime).GetDateTime(), Is.EqualTo(current.CurrentTime));
        Assert.That(current.State, Is.EqualTo(ServerState.Running));
    }

    /// <summary>发现描述、构建信息和时间必须属于各自实例，一个实例停止不会降低另一个实例的健康状态。</summary>
    [Test]
    public async Task ProductDiscoveryClocksAndShutdownAreIsolatedAcrossServers()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var firstClock = new HandshakeClock(); var secondClock = new HandshakeClock(); secondClock.Advance(TimeSpan.FromHours(1));
        await using var first = new UaServer("urn:model:first", firstClock) { Information = new() { ProductName = "First", ProductUri = "urn:model:first-product" } };
        await using var second = new UaServer("urn:model:second", secondClock) { Information = new() { ProductName = "Second", ProductUri = "urn:model:second-product" } };
        var endpoints = new[] { SecurityHandshakeFixture.AllocateEndpoint(), SecurityHandshakeFixture.AllocateEndpoint() };
        var servers = new[] { first, second };
        for (var index = 0; index < servers.Length; index++)
        {
            var server = servers[index]; await server.StartAsync(endpoints[index], timeout.Token);
            await using var client = new UaClient(); await client.ConnectAsync(endpoints[index], timeout.Token);
            var description = (await client.GetEndpointsAsync(new GetEndpointsRequest { EndpointUrl = endpoints[index] }, timeout.Token)).Endpoints!.Single().Server;
            Assert.That(description.ApplicationUri, Is.EqualTo(server.ApplicationUri));
            Assert.That(description.ProductUri, Is.EqualTo(server.Information.ProductUri));
            Assert.That(description.ApplicationName.Text, Is.EqualTo(server.Information.ProductName));
            var found = (await client.FindServersAsync(new FindServersRequest { EndpointUrl = endpoints[index] }, timeout.Token)).Servers!.Single();
            Assert.That(found.ProductUri, Is.EqualTo(server.Information.ProductUri));
            await client.OpenSessionAsync(timeout.Token);
            var response = await client.ReadAsync(new ReadRequest
            {
                NodesToRead = new[] { new ReadValueId {
                NodeId = UaNodeIds.ServerStatusBuildInfoProductUri, AttributeId = UaAttributeIds.Value } }
            }, timeout.Token);
            Assert.That(response.Results!.Single().Value!.Value.Value, Is.EqualTo(server.Information.ProductUri));
        }
        Assert.That(second.ServerStatus.StartTime - first.ServerStatus.StartTime, Is.EqualTo(TimeSpan.FromHours(1)));
        firstClock.Advance(TimeSpan.FromSeconds(4)); await first.DisposeAsync();
        Assert.That(first.ServerStatus.State, Is.EqualTo(ServerState.Shutdown));
        Assert.That(second.ServerStatus.State, Is.EqualTo(ServerState.Running));
        Assert.That(second.ServerStatus.ServiceLevel, Is.EqualTo(byte.MaxValue));
        Assert.That(second.ServerStatus.CurrentTime - first.ServerStatus.CurrentTime, Is.EqualTo(TimeSpan.FromHours(1) - TimeSpan.FromSeconds(4)));
    }

    /// <summary>动态CurrentTime通过普通共享采样进入通知，宿主无需手动更新值或新增专用后台任务。</summary>
    [Test]
    public async Task CurrentTimeIsSampledAndPublishedFromTheLiveClock()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clock = new HandshakeClock(); await using var server = new UaServer(timeProvider: clock);
        await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint(), timeout.Token);
        var owner = new UaNodeId("server-model-owner");
        var header = new RequestHeader { AuthenticationToken = owner };
        var subscription = server.Subscriptions.Create(new CreateSubscriptionRequest
        {
            RequestHeader = header,
            RequestedPublishingInterval = 20,
            RequestedMaxKeepAliveCount = 10,
            RequestedLifetimeCount = 100,
            PublishingEnabled = true
        });
        var created = server.Subscriptions.CreateItems(new CreateMonitoredItemsRequest
        {
            RequestHeader = header,
            SubscriptionId = subscription.SubscriptionId,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest { ItemToMonitor = new() { NodeId = UaNodeIds.ServerStatusCurrentTime,
                AttributeId = UaAttributeIds.Value }, MonitoringMode = MonitoringMode.Reporting,
                RequestedParameters = new() { ClientHandle = 57, SamplingInterval = 20, QueueSize = 2 } } }
        });
        Assert.That(created.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        for (var step = 1; step <= 2; step++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(20)); server.Subscriptions.ProcessDueWork();
            var response = await server.Subscriptions.Publish(new PublishRequest { RequestHeader = header }, timeout.Token);
            Assert.That(response.SubscriptionId, Is.EqualTo(subscription.SubscriptionId));
            var change = (DataChangeNotification)UaMessageEncoding.DecodeExtension(response.NotificationMessage.NotificationData!.Single())!;
            var notifications = change.MonitoredItems!; Assert.That(notifications, Is.Not.Empty);
            Assert.That(notifications.Last().ClientHandle, Is.EqualTo(57));
            Assert.That(notifications.Last().Value.StatusCode, Is.EqualTo(UaStatusCodes.Good));
            Assert.That(notifications.Last().Value.Value!.Value.GetDateTime(), Is.EqualTo(clock.GetUtcNow().UtcDateTime));
        }
    }

    /// <summary>固定字段预期来自标准BuildInfo线合同，字符串按Int32字节长度而非BinaryReader的七位长度读取。</summary>
    private static void AssertBuild(BinaryReader reader, UaServerInformation expected)
    {
        foreach (var text in new[] { expected.ProductUri, expected.ManufacturerName, expected.ProductName, expected.SoftwareVersion, expected.BuildNumber })
        {
            var length = reader.ReadInt32(); Assert.That(length, Is.EqualTo(Encoding.UTF8.GetByteCount(text)));
            Assert.That(Encoding.UTF8.GetString(reader.ReadBytes(length)), Is.EqualTo(text));
        }
        Assert.That(reader.ReadInt64(), Is.EqualTo(expected.BuildDate.ToFileTimeUtc()));
    }

    /// <summary>读回前要求节点存在且品质正确，避免默认值掩盖缺失或坏品质。</summary>
    private static UaVariant Read(UaServer server, UaNodeId id)
    {
        Assert.That(server.AddressSpace.TryGetNode(id, out var node), Is.True);
        var result = node!.Read(UaAttributeIds.Value); Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        return result.Value!.Value;
    }

    /// <summary>线上浏览只取指定正向关系，保留类型及命名空间供断言核对。</summary>
    private static async Task<ReferenceDescription[]> Browse(UaClient client, UaNodeId id, UaNodeId reference, CancellationToken cancellationToken)
    {
        var result = await client.BrowseAsync(new BrowseRequest
        {
            NodesToBrowse = new[] { new BrowseDescription {
            NodeId = id, ReferenceTypeId = reference, BrowseDirection = BrowseDirection.Forward, ResultMask = UaBrowseResultMasks.All } }
        }, cancellationToken);
        Assert.That(result.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good)); return result.Results![0].References!;
    }
}
