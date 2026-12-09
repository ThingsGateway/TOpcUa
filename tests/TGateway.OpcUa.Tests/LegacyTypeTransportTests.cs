using System;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;
using TGateway.OpcUa.Verification;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 在真实 Foundation TCP 上验证旧版字典、现代依赖及分页发现，不向客户端预置业务类型。
/// </summary>
public sealed class LegacyTypeTransportTests
{
    /// <summary>
    /// 没有 DataTypeDefinition 的旧版结构节点。
    /// </summary>
    private static readonly UaNodeId Frame = new("Legacy.Frame", 1);

    /// <summary>
    /// 旧版枚举只有数据类型节点，不具有 ExtensionObject 编码节点。
    /// </summary>
    private static readonly UaNodeId Mode = new("Legacy.Mode", 1);

    /// <summary>
    /// 旧版结构的真实二进制编码身份。
    /// </summary>
    private static readonly UaNodeId FrameEncoding = new("Legacy.Frame.Binary", 1);

    /// <summary>
    /// 编码到字典之间的描述变量，其值决定 schema 类型名称。
    /// </summary>
    private static readonly UaNodeId FrameDescription = new("Legacy.Frame.Description", 1);

    /// <summary>
    /// 发布字典原始 UTF-8 字节的可写变量，用于验证故障后的正常重载。
    /// </summary>
    private static readonly UaNodeId Dictionary = new("Legacy.Dictionary", 1);

    /// <summary>
    /// 结构字段依赖的现代 DataTypeDefinition 类型。
    /// </summary>
    private static readonly UaNodeId Inner = new("Modern.Inner", 1);

    /// <summary>
    /// 现代依赖的二进制编码身份。
    /// </summary>
    private static readonly UaNodeId InnerEncoding = new("Modern.Inner.Binary", 1);

    /// <summary>
    /// 实际读写目标，初值直接按独立线格式字节构造。
    /// </summary>
    private static readonly UaNodeId ValueNode = new("Legacy.Value", 1);

    /// <summary>
    /// 空可选掩码、枚举负二、UInt64 最大值及两项 Int32 数组的黄金正文。
    /// </summary>
    private const string InitialBytes = "00000000FEFFFFFFFFFFFFFFFFFFFFFF0200000001000000FEFFFFFF";

    /// <summary>
    /// 单引用分页不得丢失类型；发现后真实读改写、缓存命中和失效后的身份隔离均成立。
    /// </summary>
    [Test]
    public async Task LegacyDictionaryAndModernDependencySupportPagedReadWriteAndInvalidation()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = new UaServer();
        Install(server);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var reads = 0;
        var continuations = 0;
        var transport = new UaTypeDiscoveryTransport(async (request, token) =>
        {
            switch (request)
            {
                case ReadRequest read:
                    Interlocked.Increment(ref reads);
                    return await client.ReadAsync(read, token);
                case BrowseRequest browse:
                    browse.RequestedMaxReferencesPerNode = 1;
                    return await client.BrowseAsync(browse, token);
                case BrowseNextRequest next:
                    Interlocked.Increment(ref continuations);
                    return await client.BrowseNextAsync(next, token);
                default:
                    throw new InvalidOperationException("Unexpected legacy type discovery service.");
            }
        });
        using var loader = new UaComplexTypeLoader(transport);
        var descriptor = await loader.LoadAsync(Frame, timeout.Token);
        Assert.That(descriptor.NamespaceUri, Is.EqualTo(server.ApplicationUri));
        Assert.That(descriptor.BinaryEncodingId, Is.EqualTo(FrameEncoding));
        Assert.That(descriptor.Kind, Is.EqualTo(UaTypeKind.OptionalStructure));
        Assert.That(descriptor.Fields.Select(field => field.Name), Is.EqualTo(new[] { "State", "Nested", "Samples", "Text" }));
        Assert.That(continuations, Is.GreaterThan(0));
        Assert.That(loader.Registry.TryGet(Mode, out var enumeration), Is.True);
        Assert.That(enumeration!.EnumMembers.Select(member => member.Value), Is.EqualTo(new long[] { 1, -2 }));
        Assert.That(loader.Registry.TryGet(Inner, out var inner), Is.True);
        Assert.That(inner!.BinaryEncodingId, Is.EqualTo(InnerEncoding));
        var value = loader.Registry.Decode(await ReadValueAsync(client, timeout.Token))!;
        Assert.That(value["State"], Is.EqualTo(-2));
        Assert.That(((UaStructureValue)value["Nested"]!)["Counter"], Is.EqualTo(ulong.MaxValue));
        Assert.That(value["Samples"], Is.EqualTo(new[] { 1, -2 }));
        Assert.That(value.IsPresent(descriptor.GetFieldIndex("Text")), Is.False);
        var readsBeforeCache = reads;
        Assert.That(await loader.LoadAsync(Frame, timeout.Token), Is.SameAs(descriptor));
        Assert.That(reads, Is.EqualTo(readsBeforeCache));
        value["Text"] = "updated";
        ((UaStructureValue)value["Nested"]!)["Counter"] = 7UL;
        var write = await client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[] { new WriteValue { NodeId = ValueNode, AttributeId = UaAttributeIds.Value,
                Value = new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, loader.Registry.Encode(value))) } }
        }, timeout.Token);
        Assert.That(write.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        var stored = await ReadValueAsync(client, timeout.Token);
        Assert.That(Convert.ToHexString(stored.Body!), Is.EqualTo("01000000FEFFFFFF07000000000000000200000001000000FEFFFFFF0700000075706461746564"));
        loader.Invalidate();
        var current = await loader.LoadAsync(Frame, timeout.Token);
        Assert.That(current, Is.Not.SameAs(descriptor));
        Assert.That(reads, Is.GreaterThan(readsBeforeCache));
        Assert.That(Assert.Throws<UaException>(() => loader.Registry.Encode(value))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(loader.Registry.Decode(stored)!["Text"], Is.EqualTo("updated"));
    }

    /// <summary>类型属性读取遇到低于请求数的服务限制后缩批，并按原属性顺序恢复完整结构定义。</summary>
    [TestCase(0)]
    [TestCase(10_000)]
    public async Task TypeMetadataReadAdaptsToLowerServiceOperationLimit(int advertisedLimit)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = new UaServer();
        Install(server);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var readSizes = new System.Collections.Concurrent.ConcurrentQueue<int>();
        var browseSizes = new System.Collections.Concurrent.ConcurrentQueue<int>();
        var transport = new UaTypeDiscoveryTransport(async (request, token) =>
        {
            switch (request)
            {
                case ReadRequest read:
                    var count = read.NodesToRead!.Length;
                    readSizes.Enqueue(count);
                    if (count > 1)
                        return new ReadResponse { ResponseHeader = new ResponseHeader { ServiceResult = UaStatusCodes.BadTooManyOperations } };
                    return await client.ReadAsync(read, token);
                case BrowseRequest browse:
                    browseSizes.Enqueue(browse.NodesToBrowse!.Length);
                    return await client.BrowseAsync(browse, token);
                case BrowseNextRequest next:
                    return await client.BrowseNextAsync(next, token);
                default:
                    throw new InvalidOperationException("Unexpected complex type discovery service.");
            }
        });
        using var loader = new UaComplexTypeLoader(transport, advertisedLimit, 10_000);

        var descriptor = await loader.LoadAsync(Frame, timeout.Token);

        Assert.That(descriptor.NamespaceUri, Is.EqualTo(server.ApplicationUri));
        Assert.That(descriptor.Fields.Select(field => field.Name), Is.EqualTo(new[] { "State", "Nested", "Samples", "Text" }));
        Assert.That(loader.Registry.TryGet(Inner, out var inner), Is.True);
        Assert.That(inner!.Fields.Single().Name, Is.EqualTo("Counter"));
        Assert.That(readSizes.Take(4), Is.EqualTo(new[] { 1, 3, 2, 1 }));
        Assert.That(browseSizes.Any(static count => count > 1), Is.True);
        Assert.That(loader.Registry.TryGet(Mode, out _), Is.True);
    }

    /// <summary>旧式类型目录浏览遇到实际上限低于已公布值时缩小请求并完整恢复类型身份。</summary>
    [TestCase(0)]
    [TestCase(10_000)]
    public async Task TypeHierarchyBrowseAdaptsToLowerServiceOperationLimit(int advertisedLimit)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = new UaServer();
        Install(server);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var browseSizes = new System.Collections.Concurrent.ConcurrentQueue<(int Count, bool Accepted)>();
        var transport = new UaTypeDiscoveryTransport(async (request, token) =>
        {
            switch (request)
            {
                case ReadRequest read:
                    return await client.ReadAsync(read, token);
                case BrowseRequest browse:
                    var count = browse.NodesToBrowse!.Length;
                    var accepted = count <= 1;
                    browseSizes.Enqueue((count, accepted));
                    if (!accepted)
                        return new BrowseResponse { ResponseHeader = new ResponseHeader { ServiceResult = UaStatusCodes.BadTooManyOperations } };
                    return await client.BrowseAsync(browse, token);
                case BrowseNextRequest next:
                    return await client.BrowseNextAsync(next, token);
                default:
                    throw new InvalidOperationException("Unexpected complex type discovery service.");
            }
        });
        using var loader = new UaComplexTypeLoader(transport, 10_000, advertisedLimit);

        var descriptor = await loader.LoadAsync(Frame, timeout.Token);

        Assert.That(descriptor.Fields.Select(field => field.Name), Is.EqualTo(new[] { "State", "Nested", "Samples", "Text" }));
        Assert.That(loader.Registry.TryGet(Inner, out var inner), Is.True);
        Assert.That(inner!.Fields.Single().Name, Is.EqualTo("Counter"));
        var requests = browseSizes.ToArray();
        Assert.That(requests.Any(static request => !request.Accepted && request.Count > 1), Is.True);
        var acceptedSizes = requests.Where(static request => request.Accepted).Select(static request => request.Count).ToArray();
        Assert.That(acceptedSizes, Is.Not.Empty);
        Assert.That(acceptedSizes, Is.All.EqualTo(1));
    }

    /// <summary>已知单次操作上限为一时，类型属性和旧式目录从首批起即遵守限制。</summary>
    [Test]
    public async Task TypeDiscoveryRespectsKnownServiceOperationLimits()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = new UaServer { MaximumServiceOperations = 1 };
        Install(server);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var requestSizes = new System.Collections.Concurrent.ConcurrentQueue<int>();
        var transport = new UaTypeDiscoveryTransport(async (request, token) =>
        {
            switch (request)
            {
                case ReadRequest read:
                    requestSizes.Enqueue(read.NodesToRead!.Length);
                    return await client.ReadAsync(read, token);
                case BrowseRequest browse:
                    requestSizes.Enqueue(browse.NodesToBrowse!.Length);
                    return await client.BrowseAsync(browse, token);
                case BrowseNextRequest next:
                    return await client.BrowseNextAsync(next, token);
                default:
                    throw new InvalidOperationException("Unexpected complex type discovery service.");
            }
        });
        using var loader = new UaComplexTypeLoader(transport, 1, 1);

        var descriptor = await loader.LoadAsync(Frame, timeout.Token);

        Assert.That(descriptor.BinaryEncodingId, Is.EqualTo(FrameEncoding));
        Assert.That(descriptor.Fields.Select(field => field.Name), Is.EqualTo(new[] { "State", "Nested", "Samples", "Text" }));
        Assert.That(requestSizes, Is.Not.Empty);
        Assert.That(requestSizes, Is.All.EqualTo(1));
    }

    /// <summary>
    /// 无效长度类型和错误描述身份都不能发布部分模型，纠正远端后相同装载器能够重试。
    /// </summary>
    [TestCase(false, TestName = "LegacyDiscovery_InvalidLengthThenRetry")]
    [TestCase(true, TestName = "LegacyDiscovery_MismatchedDescriptionThenRetry")]
    public async Task InvalidDictionaryDoesNotPublishAndCanRecover(bool mismatchedDescription)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = new UaServer();
        Install(server);
        Assert.That(server.AddressSpace.TryGetNode(mismatchedDescription ? FrameDescription : Dictionary, out var changed), Is.True);
        var invalid = mismatchedDescription
            ? new UaVariant(UaBuiltInType.String, "Mode")
            : new UaVariant(UaBuiltInType.ByteString, Encoding.UTF8.GetBytes(Schema(server.ApplicationUri)
                .Replace("Name=\"NoOfSamples\" TypeName=\"b:Int32\"", "Name=\"NoOfSamples\" TypeName=\"b:UInt16\"", StringComparison.Ordinal)));
        Assert.That(changed!.Write(new UaDataValue(invalid), DateTime.UtcNow), Is.EqualTo(UaStatusCodes.Good));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        using var loader = new UaComplexTypeLoader(client);
        var error = await Assert.ThrowsAsync<UaException>(async () => await loader.LoadAsync(Frame, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(loader.Registry.TryGet(Frame, out _), Is.False);
        Assert.That(loader.Registry.TryGet(Mode, out _), Is.False);
        Assert.That(loader.Registry.TryGet(Inner, out _), Is.False);
        var repaired = mismatchedDescription ? new UaVariant(UaBuiltInType.String, "Frame")
            : new UaVariant(UaBuiltInType.ByteString, Encoding.UTF8.GetBytes(Schema(server.ApplicationUri)));
        Assert.That(changed.Write(new UaDataValue(repaired), DateTime.UtcNow), Is.EqualTo(UaStatusCodes.Good));
        Assert.That((await loader.LoadAsync(Frame, timeout.Token)).BinaryEncodingId, Is.EqualTo(FrameEncoding));
        Assert.That(loader.Registry.Decode(await ReadValueAsync(client, timeout.Token))!["Samples"], Is.EqualTo(new[] { 1, -2 }));
    }

    /// <summary>
    /// 导入仅使用服务器发布的字典；同名类型依 URI 区分，缺少导入时失败且补齐后可重试。
    /// </summary>
    [Test]
    public async Task ImportedDictionaryUsesUriIdentityAndMissingImportCanRecover()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = new UaServer();
        Install(server);
        const string importedUri = "urn:legacy:imported";
        var index = server.AddressSpace.RegisterNamespace(importedUri);
        var payload = new UaNodeId("Imported.Frame", index);
        var payloadEncoding = new UaNodeId("Imported.Frame.Binary", index);
        var payloadDescription = new UaNodeId("Imported.Frame.Description", index);
        var importedDictionary = new UaNodeId("Imported.Dictionary", index);
        server.AddressSpace.AddNode(new UaNode(UaNodeIds.OPCBinarySchemaTypeSystem, NodeClass.Object,
            new UaQualifiedName(0, "OPC Binary"), new UaLocalizedText("OPC Binary")));
        server.AddressSpace.AddReference(UaNodeIds.OPCBinarySchemaTypeSystem, UaNodeIds.HasComponent, Dictionary);
        Assert.That(server.AddressSpace.TryGetNode(Dictionary, out var dictionary), Is.True);
        var schema = Schema(server.ApplicationUri).Replace("TargetNamespace=", "xmlns:p=\"" + importedUri + "\" TargetNamespace=", StringComparison.Ordinal)
            .Replace("<b:StructuredType Name=\"Frame\">", "<b:Import Namespace=\"" + importedUri
                + "\" Location=\"https://must-not-be-read.invalid/model.bsd\"/><b:StructuredType Name=\"Frame\">", StringComparison.Ordinal)
            .Replace("TypeName=\"t:Inner\"", "TypeName=\"p:Frame\"", StringComparison.Ordinal);
        Assert.That(dictionary!.Write(new UaDataValue(new UaVariant(UaBuiltInType.ByteString, Encoding.UTF8.GetBytes(schema))), DateTime.UtcNow),
            Is.EqualTo(UaStatusCodes.Good));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        using var loader = new UaComplexTypeLoader(client);
        var error = await Assert.ThrowsAsync<UaException>(async () => await loader.LoadAsync(Frame, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(loader.Registry.TryGet(Frame, out _), Is.False);
        server.AddressSpace.AddNode(new UaNode(payload, NodeClass.DataType, new UaQualifiedName(index, "Frame"), new UaLocalizedText("Frame")));
        server.AddressSpace.AddReference(UaNodeIds.Structure, UaNodeIds.HasSubtype, payload);
        server.AddressSpace.AddNode(new UaNode(payloadEncoding, NodeClass.Object, new UaQualifiedName(0, "Default Binary"), new UaLocalizedText("Default Binary")));
        server.AddressSpace.AddReference(payload, UaNodeIds.HasEncoding, payloadEncoding);
        server.AddressSpace.AddNode(new UaNode(payloadDescription, NodeClass.Variable, new UaQualifiedName(index, "Frame"), new UaLocalizedText("Frame"),
            UaNodeIds.String, new UaDataValue(new UaVariant(UaBuiltInType.String, "Frame"))));
        var imported = $$"""
            <b:TypeDictionary xmlns:b="http://opcfoundation.org/BinarySchema/" TargetNamespace="{{importedUri}}">
              <b:StructuredType Name="Frame"><b:Field Name="Counter" TypeName="b:UInt64" /></b:StructuredType>
            </b:TypeDictionary>
            """;
        server.AddressSpace.AddNode(new UaNode(importedDictionary, NodeClass.Variable, new UaQualifiedName(index, "Dictionary"), new UaLocalizedText("Dictionary"),
            UaNodeIds.ByteString, new UaDataValue(new UaVariant(UaBuiltInType.ByteString, Encoding.UTF8.GetBytes(imported)))));
        server.AddressSpace.AddReference(payloadEncoding, UaNodeIds.HasDescription, payloadDescription);
        server.AddressSpace.AddReference(importedDictionary, UaNodeIds.HasComponent, payloadDescription);
        server.AddressSpace.AddReference(UaNodeIds.OPCBinarySchemaTypeSystem, UaNodeIds.HasComponent, importedDictionary);
        var root = await loader.LoadAsync(Frame, timeout.Token);
        Assert.That(root.Fields.Single(field => field.Name == "Nested").DataTypeId, Is.EqualTo(payload));
        Assert.That(loader.Registry.TryGet(payload, out var nested), Is.True);
        Assert.That(nested!.NamespaceUri, Is.EqualTo(importedUri));
        Assert.That(nested.BinaryEncodingId, Is.EqualTo(payloadEncoding));
        var value = loader.Registry.Decode(await ReadValueAsync(client, timeout.Token))!;
        Assert.That(((UaStructureValue)value["Nested"]!)["Counter"], Is.EqualTo(ulong.MaxValue));
        Assert.That(Convert.ToHexString(loader.Registry.Encode(value).Body!), Is.EqualTo(InitialBytes));
    }

    /// <summary>
    /// 批量类型浏览中一项失败时，当前项和尚未处理项的续点全部释放，后继装载不受污染。
    /// </summary>
    [Test]
    public async Task FailedHierarchyBatchReleasesAllContinuationPointsAndAllowsRetry()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = new UaServer();
        Install(server);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        byte[][] points = Array.Empty<byte[]>();
        var releases = 0;
        var transport = new UaTypeDiscoveryTransport(async (request, token) =>
        {
            switch (request)
            {
                case ReadRequest read:
                    return await client.ReadAsync(read, token);
                case BrowseRequest browse:
                    browse.RequestedMaxReferencesPerNode = 1;
                    var response = await client.BrowseAsync(browse, token);
                    if (points.Length == 0 && browse.NodesToBrowse!.Length > 1)
                    {
                        points = response.Results!.Where(result => result.ContinuationPoint is { Length: > 0 })
                            .Select(result => result.ContinuationPoint!).ToArray();
                        response.Results![0].StatusCode = UaStatusCodes.BadUnexpectedError;
                    }
                    return response;
                case BrowseNextRequest next:
                    if (next.ReleaseContinuationPoints)
                    {
                        releases += next.ContinuationPoints!.Length;
                    }
                    return await client.BrowseNextAsync(next, token);
                default:
                    throw new InvalidOperationException("Unexpected legacy type discovery service.");
            }
        });
        using var loader = new UaComplexTypeLoader(transport);
        var error = await Assert.ThrowsAsync<UaException>(async () => await loader.LoadAsync(Frame, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadUnexpectedError));
        Assert.That(points.Length, Is.GreaterThanOrEqualTo(2));
        Assert.That(releases, Is.EqualTo(points.Length));
        Assert.That(loader.Registry.TryGet(Frame, out _), Is.False);
        var retired = await client.BrowseNextAsync(new BrowseNextRequest { ContinuationPoints = points }, timeout.Token);
        Assert.That(retired.Results!.Select(result => result.StatusCode), Is.All.EqualTo(UaStatusCodes.BadContinuationPointInvalid));
        Assert.That((await loader.LoadAsync(Frame, timeout.Token)).BinaryEncodingId, Is.EqualTo(FrameEncoding));
        Assert.That(loader.Registry.Decode(await ReadValueAsync(client, timeout.Token))!["State"], Is.EqualTo(-2));
    }

    /// <summary>
    /// 直接装载枚举时保留字典、连续标签、稀疏值及具名字段元数据，符号名称不能被显示文本替换。
    /// </summary>
    [TestCase("dictionary", TestName = "LegacyEnumeration_BinaryDictionary")]
    [TestCase("strings", TestName = "LegacyEnumeration_EnumStrings")]
    [TestCase("values", TestName = "LegacyEnumeration_SparseEnumValues")]
    [TestCase("namedValues", TestName = "LegacyEnumeration_NamedEnumFields")]
    public async Task DirectEnumerationDiscoveryPreservesItsPublishedMetadata(string source)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = new UaServer();
        Install(server);
        if (source == "dictionary")
        {
            server.AddressSpace.AddNode(new UaNode(UaNodeIds.OPCBinarySchemaTypeSystem, NodeClass.Object,
                new UaQualifiedName(0, "OPC Binary"), new UaLocalizedText("OPC Binary")));
            server.AddressSpace.AddReference(UaNodeIds.OPCBinarySchemaTypeSystem, UaNodeIds.HasComponent, Dictionary);
        }
        else
        {
            var property = new UaNodeId("Legacy.Mode.Labels", 1);
            var variant = source == "strings"
                ? new UaVariant(UaBuiltInType.LocalizedText, new[] { new UaLocalizedText("Ready"), new UaLocalizedText("Idle") }, true)
                : source == "namedValues" ? new UaVariant(UaBuiltInType.ExtensionObject, new[]
                {
                    UaMessageEncoding.EncodeExtension(new EnumField { Name = "Failure", Value = -2,
                        DisplayName = new UaLocalizedText("故障", "zh-CN"), Description = new UaLocalizedText("Faulted state", "en") }),
                    UaMessageEncoding.EncodeExtension(new EnumField { Name = "Running", Value = 5,
                        DisplayName = new UaLocalizedText("运行", "zh-CN"), Description = new UaLocalizedText("Active state", "en") })
                }, true)
                : new UaVariant(UaBuiltInType.ExtensionObject, new[]
                {
                    UaMessageEncoding.EncodeExtension(new EnumValueType { Value = -2, DisplayName = new UaLocalizedText("Failure"), Description = new UaLocalizedText("Faulted state") }),
                    UaMessageEncoding.EncodeExtension(new EnumValueType { Value = 5, DisplayName = new UaLocalizedText("Running"), Description = new UaLocalizedText("Active state") })
                }, true);
            server.AddressSpace.AddNode(new UaNode(property, NodeClass.Variable,
                new UaQualifiedName(0, source == "strings" ? "EnumStrings" : "EnumValues"), new UaLocalizedText("Labels"),
                source == "strings" ? UaNodeIds.LocalizedText : UaNodeIds.Structure,
                new UaDataValue(variant), valueRank: UaValueRanks.OneDimension));
            server.AddressSpace.AddReference(Mode, UaNodeIds.HasProperty, property);
        }
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        using var loader = new UaComplexTypeLoader(client);
        var descriptor = await loader.LoadAsync(Mode, timeout.Token);
        Assert.That(descriptor.Kind, Is.EqualTo(UaTypeKind.Enumeration));
        Assert.That(descriptor.DataTypeId, Is.EqualTo(Mode));
        Assert.That(descriptor.NamespaceUri, Is.EqualTo(server.ApplicationUri));
        Assert.That(descriptor.EnumStorage, Is.EqualTo(UaBuiltInType.Int32));
        var expectedValues = source == "dictionary" ? new long[] { 1, -2 }
            : source == "strings" ? new long[] { 0, 1 } : new long[] { -2, 5 };
        var expectedNames = source == "dictionary" ? new[] { "Ready", "Failure" }
            : source == "strings" ? new[] { "Ready", "Idle" } : new[] { "Failure", "Running" };
        Assert.That(descriptor.EnumMembers.Select(member => member.Value), Is.EqualTo(expectedValues));
        Assert.That(descriptor.EnumMembers.Select(member => member.Name), Is.EqualTo(expectedNames));
        if (source == "values" || source == "namedValues")
        {
            Assert.That(descriptor.EnumMembers.Select(member => member.Description.Text), Is.EqualTo(new[] { "Faulted state", "Active state" }));
        }
        if (source == "namedValues")
        {
            Assert.That(descriptor.EnumMembers.Select(member => member.DisplayName),
                Is.EqualTo(new[] { new UaLocalizedText("故障", "zh-CN"), new UaLocalizedText("运行", "zh-CN") }));
            Assert.That(descriptor.EnumMembers.Select(member => member.Description.Locale), Is.All.EqualTo("en"));
        }
        Assert.That(await loader.LoadAsync(Mode, timeout.Token), Is.SameAs(descriptor));
    }

    /// <summary>
    /// 仅服务端安装模型和编码对象，客户端必须通过标准协议查到字典与依赖。
    /// </summary>
    private static void Install(UaServer server)
    {
        var space = server.AddressSpace;
        space.AddNode(new UaNode(Frame, NodeClass.DataType, new UaQualifiedName(1, "Frame"), new UaLocalizedText("Frame")));
        space.AddNode(new UaNode(Mode, NodeClass.DataType, new UaQualifiedName(1, "Mode"), new UaLocalizedText("Mode")));
        space.AddNode(new UaNode(Inner, NodeClass.DataType, new UaQualifiedName(1, "Inner"), new UaLocalizedText("Inner"),
            dataTypeDefinition: new StructureDefinition { DefaultEncodingId = InnerEncoding, BaseDataType = UaNodeIds.Structure,
                Fields = new[] { new StructureField { Name = "Counter", DataType = UaNodeIds.UInt64, ValueRank = UaValueRanks.Scalar } } }));
        space.AddReference(UaNodeIds.Structure, UaNodeIds.HasSubtype, Frame);
        space.AddReference(UaNodeIds.Structure, UaNodeIds.HasSubtype, Inner);
        space.AddReference(UaNodeIds.Enumeration, UaNodeIds.HasSubtype, Mode);
        foreach (var encoding in new[] { FrameEncoding, InnerEncoding })
        {
            space.AddNode(new UaNode(encoding, NodeClass.Object, new UaQualifiedName(0, "Default Binary"), new UaLocalizedText("Default Binary")));
        }
        space.AddReference(Frame, UaNodeIds.HasEncoding, FrameEncoding);
        space.AddReference(Inner, UaNodeIds.HasEncoding, InnerEncoding);
        space.AddNode(new UaNode(FrameDescription, NodeClass.Variable, new UaQualifiedName(1, "Frame"), new UaLocalizedText("Frame"),
            UaNodeIds.String, new UaDataValue(new UaVariant(UaBuiltInType.String, "Frame")), writable: true));
        space.AddNode(new UaNode(Dictionary, NodeClass.Variable, new UaQualifiedName(1, "Dictionary"), new UaLocalizedText("Dictionary"),
            UaNodeIds.ByteString, new UaDataValue(new UaVariant(UaBuiltInType.ByteString, Encoding.UTF8.GetBytes(Schema(server.ApplicationUri)))), writable: true));
        space.AddReference(FrameEncoding, UaNodeIds.HasDescription, FrameDescription);
        space.AddReference(Dictionary, UaNodeIds.HasComponent, FrameDescription);
        space.AddNode(new UaNode(ValueNode, NodeClass.Variable, new UaQualifiedName(1, "Value"), new UaLocalizedText("Value"), Frame,
            new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject,
                new UaExtensionObject(FrameEncoding, (byte)UaExtensionObjectEncodings.Binary, Convert.FromHexString(InitialBytes)))), writable: true));
    }

    /// <summary>
    /// 字典声明类型身份来自服务器 URI，不将固定 namespace 索引写入 XML 输入。
    /// </summary>
    private static string Schema(string uri)
    {
        return $$"""
            <b:TypeDictionary xmlns:b="http://opcfoundation.org/BinarySchema/" xmlns:t="{{uri}}" TargetNamespace="{{uri}}">
              <b:StructuredType Name="Frame">
                <b:Field Name="HasText" TypeName="b:Bit" />
                <b:Field Name="Reserved" TypeName="b:Bit" Length="31" />
                <b:Field Name="State" TypeName="t:Mode" />
                <b:Field Name="Nested" TypeName="t:Inner" />
                <b:Field Name="NoOfSamples" TypeName="b:Int32" />
                <b:Field Name="Samples" TypeName="b:Int32" LengthField="NoOfSamples" />
                <b:Field Name="Text" TypeName="b:String" SwitchField="HasText" />
              </b:StructuredType>
              <b:EnumeratedType Name="Mode" LengthInBits="32">
                <b:EnumeratedValue Name="Ready" Value="1" />
                <b:EnumeratedValue Name="Failure" Value="-2" />
              </b:EnumeratedType>
            </b:TypeDictionary>
            """;
    }

    /// <summary>
    /// 读回实际服务器值并核对逐项状态，避免写成功状态与真实副作用脱节。
    /// </summary>
    private static async Task<UaExtensionObject> ReadValueAsync(UaClient client, CancellationToken cancellationToken)
    {
        var read = await client.ReadAsync(new ReadRequest { TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { new ReadValueId { NodeId = ValueNode, AttributeId = UaAttributeIds.Value } } }, cancellationToken);
        Assert.That(read.Results, Has.Length.EqualTo(1));
        Assert.That(read.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        return (UaExtensionObject)read.Results[0].Value!.Value.Value!;
    }
}
