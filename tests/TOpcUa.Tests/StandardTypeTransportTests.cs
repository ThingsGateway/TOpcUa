using System;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 新增标准类型经真实 TCP、动态发现和静态模型交叉消费，确保类型目录可被实际客户端使用。
/// </summary>
public sealed class StandardTypeTransportTests
{
    /// <summary>
    /// 日志存在位和信任列表从服务端定义发现，动态修改经 Write 回到静态模型，类型错误不能污染已提交值。
    /// </summary>
    [Test]
    public async Task DiscoveredLogAndTrustListsCrossTypedCodecsOverTcp()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await using var server = new UaServer();
        var log = new LogRecord
        {
            Severity = 321,
            HasSourceName = true,
            SourceName = null,
            HasTraceContext = true,
            TraceContext = new TraceContextDataType { SpanId = ulong.MaxValue, ParentSpanId = 7, ParentIdentifier = "parent" }
        };
        var logId = Install(server, "Log", UaDataTypeIds.LogRecord, log);
        var trustId = Install(server, "Trust", UaDataTypeIds.TrustListDataType, new TrustListDataType
        {
            SpecifiedLists = (uint)TrustListMasks.TrustedCertificates,
            TrustedCertificates = new[] { new byte[] { 1, 2 }, null! },
            IssuerCrls = Array.Empty<byte[]>()
        });
        await using var client = await Connect(server, timeout.Token);
        using var loader = new UaComplexTypeLoader(client);
        var descriptor = await loader.LoadAsync(new UaNodeId(UaDataTypeIds.LogRecord), timeout.Token);
        Assert.That(descriptor.Kind, Is.EqualTo(UaTypeKind.OptionalStructure));
        Assert.That(descriptor.Fields.Where(field => field.IsOptional).Select(field => field.Name),
            Is.EqualTo(new[] { "EventType", "SourceNode", "SourceName", "TraceContext", "AdditionalData" }));
        Assert.That(descriptor.XmlEncodingId, Is.EqualTo(UaXmlEncodingIds.LogRecord));
        Assert.That(descriptor.XmlNamespaceUri, Is.EqualTo(UaXmlNames.TypesNamespace));
        await loader.LoadAsync(new UaNodeId(UaDataTypeIds.TrustListDataType), timeout.Token);
        var read = await client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { Read(logId), Read(trustId) }
        }, timeout.Token);
        Assert.That(read.Results!.Select(item => item.StatusCode), Is.All.EqualTo(UaStatusCodes.Good));
        var dynamicLog = loader.Registry.Decode(Extension(read.Results![0]))!;
        Assert.That(dynamicLog.IsPresent(descriptor.GetFieldIndex("SourceName")), Is.True);
        Assert.That(dynamicLog["SourceName"], Is.Null);
        var trace = (UaStructureValue)dynamicLog["TraceContext"]!;
        Assert.That(trace["SpanId"], Is.EqualTo(ulong.MaxValue));
        Assert.That(trace["ParentSpanId"], Is.EqualTo(7ul));
        Assert.That(trace.Descriptor.Fields.Select(field => field.Name), Is.EqualTo(new[] { "TraceId", "SpanId", "ParentSpanId", "ParentIdentifier" }));
        var dynamicTrust = loader.Registry.Decode(Extension(read.Results[1]))!;
        var certificates = (byte[][])dynamicTrust["TrustedCertificates"]!;
        Assert.That(certificates[0], Is.EqualTo(new byte[] { 1, 2 }));
        Assert.That(certificates[1], Is.Null);
        Assert.That(dynamicTrust["IssuerCrls"], Is.Empty);
        dynamicLog["SourceName"] = "updated";
        dynamicLog["AdditionalData"] = Array.Empty<UaStructureValue>();
        var updated = loader.Registry.Encode(dynamicLog);
        var wrong = UaMessageEncoding.EncodeExtension(new LldpTlvType { TlvType = 7, TlvInfo = new byte[] { 9 } });
        var write = await client.WriteAsync(new WriteRequest { NodesToWrite = new[] { Write(logId, updated), Write(logId, wrong) } }, timeout.Token);
        Assert.That(write.Results, Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.BadTypeMismatch }));
        var verified = await client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { Read(logId), Read(logId, UaXmlNames.DefaultXml) }
        }, timeout.Token);
        Assert.That(verified.Results!.Select(item => item.StatusCode), Is.All.EqualTo(UaStatusCodes.Good));
        Assert.That(Extension(verified.Results![0]).Body, Is.EqualTo(updated.Body));
        var typed = (LogRecord)UaMessageEncoding.DecodeExtension(Extension(verified.Results[1]))!;
        Assert.That(typed.SourceName, Is.EqualTo("updated"));
        Assert.That(typed.HasAdditionalData, Is.True);
        Assert.That(typed.AdditionalData, Is.Empty);
        Assert.That(typed.TraceContext!.SpanId, Is.EqualTo(ulong.MaxValue));
    }

    /// <summary>
    /// 标准配置的继承定义、标量 URI 别名和 UInt32 位集合都从真实服务发现，动态 XML 使用标准 Types 命名空间。
    /// </summary>
    [Test]
    public async Task ConfigurationDiscoveryKeepsInheritanceAliasesAndOptionIndexes()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await using var server = new UaServer();
        var configuration = new CertificateGroupDataType
        {
            Name = "group",
            Purpose = UaNodeIds.Server,
            ValidationOptions = TrustListValidationOptions.CheckRevocationStatusOffline,
            CertificateTypes = new[] { UaNodeIds.ByteString },
            IsCertificateAssigned = new[] { true }
        };
        var id = Install(server, "Configuration", UaDataTypeIds.CertificateGroupDataType, configuration);
        await using var client = await Connect(server, timeout.Token);
        using var loader = new UaComplexTypeLoader(client);
        var descriptor = await loader.LoadAsync(new UaNodeId(UaDataTypeIds.CertificateGroupDataType), timeout.Token);
        Assert.That(descriptor.BaseDataTypeId, Is.EqualTo(new UaNodeId(UaDataTypeIds.BaseConfigurationRecordDataType)));
        Assert.That(descriptor.Fields.Select(field => field.Name), Is.EqualTo(new[] { "Name", "RecordProperties", "Purpose", "CertificateTypes", "IsCertificateAssigned", "ValidationOptions" }));
        Assert.That(loader.Registry.TryGet(new UaNodeId(UaDataTypeIds.TrustListValidationOptions), out var options), Is.True);
        Assert.That(options!.Kind, Is.EqualTo(UaTypeKind.IntegerOptionSet));
        Assert.That(options.EnumStorage, Is.EqualTo(UaBuiltInType.UInt32));
        Assert.That(options.EnumMembers.Single(member => member.Name == nameof(TrustListValidationOptions.CheckRevocationStatusOffline)).Value, Is.EqualTo(6));
        var alias = await loader.LoadAsync(new UaNodeId(UaDataTypeIds.UriString), timeout.Token);
        Assert.That(alias.Kind, Is.EqualTo(UaTypeKind.ScalarAlias));
        Assert.That(alias.EnumStorage, Is.EqualTo(UaBuiltInType.String));
        var read = await client.ReadAsync(new ReadRequest { TimestampsToReturn = TimestampsToReturn.Neither, NodesToRead = new[] { Read(id) } }, timeout.Token);
        Assert.That(read.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var value = loader.Registry.Decode(Extension(read.Results[0]))!;
        Assert.That(value["Name"], Is.EqualTo("group"));
        Assert.That(value["ValidationOptions"], Is.EqualTo((uint)TrustListValidationOptions.CheckRevocationStatusOffline));
        var xml = loader.Registry.EncodeXml(value, server.AddressSpace.TextEncodingContext);
        Assert.That(XElement.Parse(Encoding.UTF8.GetString(xml)).Name, Is.EqualTo(XName.Get(nameof(CertificateGroupDataType), UaXmlNames.TypesNamespace)));
        var typed = (CertificateGroupDataType)UaXmlEncoding.DecodeMessage(xml);
        Assert.That(typed.Name, Is.EqualTo("group"));
        Assert.That(typed.Purpose, Is.EqualTo(UaNodeIds.Server));
        Assert.That(typed.ValidationOptions, Is.EqualTo(configuration.ValidationOptions));
    }

    /// <summary>
    /// 测试变量显式引用标准数据类型身份，编解码器不能以编码节点冒充类型。
    /// </summary>
    private static UaNodeId Install(UaServer server, string name, uint dataTypeId, IUaEncodable value)
    {
        var id = new UaNodeId(name, 1);
        server.AddressSpace.AddNode(new UaNode(id, NodeClass.Variable, new UaQualifiedName(1, name), new UaLocalizedText(name),
            new UaNodeId(dataTypeId), new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, UaMessageEncoding.EncodeExtension(value))), true));
        return id;
    }

    /// <summary>
    /// 使用任务夹具分配的临时监听地址，连接未交付时由本入口清理客户端。
    /// </summary>
    private static async Task<UaClient> Connect(UaServer server, CancellationToken cancellationToken)
    {
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, cancellationToken);
        var client = new UaClient();
        try
        {
            await client.ConnectAsync(endpoint, cancellationToken);
            await client.OpenSessionAsync(cancellationToken);
            return client;
        }
        catch
        {
            await client.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// 可选编码名称仅作用于 Value，默认读取保留存储的原始 Binary 正文。
    /// </summary>
    private static ReadValueId Read(UaNodeId id, string? encoding = null) => new()
    {
        NodeId = id,
        AttributeId = UaAttributeIds.Value,
        DataEncoding = new UaQualifiedName(0, encoding)
    };

    /// <summary>
    /// 写入的 ExtensionObject 保留实际编码身份，以触发地址空间的具体标准类型校验。
    /// </summary>
    private static WriteValue Write(UaNodeId id, UaExtensionObject value) => new()
    {
        NodeId = id,
        AttributeId = UaAttributeIds.Value,
        Value = new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, value))
    };

    /// <summary>
    /// 先校验实际服务结果的 Variant 类型，再向标准或动态 codec 交付正文。
    /// </summary>
    private static UaExtensionObject Extension(UaDataValue value)
    {
        Assert.That(value.Value!.Value.Type, Is.EqualTo(UaBuiltInType.ExtensionObject));
        return (UaExtensionObject)value.Value!.Value.Value!;
    }
}
