using System;
using System.Net;
using System.Net.Sockets;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;
using TGateway.OpcUa.Generators;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 在真实 Foundation 服务上发现运行时模型并读写，模型不进入客户端源生成输入。
/// </summary>
public sealed class ComplexTypeTransportTests
{
    /// <summary>
    /// 测试自有的 Union、结构、编码及变量身份，不使用没有语义的协议数值字面量。
    /// </summary>
    private static readonly UaNodeId ChoiceTypeId = new("Choice", 1), ChoiceEncodingId = new("Choice.Binary", 1),
        SampleTypeId = new("Sample", 1), SampleEncodingId = new("Sample.Binary", 1), ValueId = new("Value", 1);

    /// <summary>
    /// 客户端只知道变量标识，通过标准 DataTypeDefinition 服务发现可选结构与 Union。
    /// </summary>
    [Test]
    public async Task DiscoveredOptionalUnionCanBeReadModifiedAndWritten()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        var port = ((IPEndPoint)socket.LocalEndpoint).Port;
        socket.Stop();
        var endpoint = $"opc.tcp://127.0.0.1:{port}/complex";
        await using var server = new UaServer();
        var union = new UaTypeDescriptor(ChoiceTypeId, ChoiceEncodingId, "Choice", UaTypeKind.Union,
            new[] { new UaFieldDescriptor("Text", UaNodeIds.String), new UaFieldDescriptor("Number", UaNodeIds.UInt64) });
        var root = new UaTypeDescriptor(SampleTypeId, SampleEncodingId, "Sample", UaTypeKind.OptionalStructure,
            new[] { new UaFieldDescriptor("Choice", union.DataTypeId), new UaFieldDescriptor("Note", UaNodeIds.String, IsOptional: true) });
        var registry = new UaComplexTypeRegistry();
        registry.Register(new[] { union, root });
        server.AddressSpace.AddNode(new UaNode(union.DataTypeId, NodeClass.DataType, new UaQualifiedName(1, "Choice"), new UaLocalizedText("Choice"),
            dataTypeDefinition: new StructureDefinition
            {
                StructureType = StructureType.Union, DefaultEncodingId = union.BinaryEncodingId, BaseDataType = UaNodeIds.Union,
                Fields = new[] { new StructureField { Name = "Text", DataType = UaNodeIds.String, ValueRank = UaValueRanks.Scalar },
                    new StructureField { Name = "Number", DataType = UaNodeIds.UInt64, ValueRank = UaValueRanks.Scalar } }
            }));
        server.AddressSpace.AddNode(new UaNode(root.DataTypeId, NodeClass.DataType, new UaQualifiedName(1, "Sample"), new UaLocalizedText("Sample"),
            dataTypeDefinition: new StructureDefinition
            {
                StructureType = StructureType.StructureWithOptionalFields, DefaultEncodingId = root.BinaryEncodingId, BaseDataType = UaNodeIds.Structure,
                Fields = new[] { new StructureField { Name = "Choice", DataType = union.DataTypeId, ValueRank = UaValueRanks.Scalar },
                    new StructureField { Name = "Note", DataType = UaNodeIds.String, ValueRank = UaValueRanks.Scalar, IsOptional = true } }
            }));
        server.AddressSpace.AddReference(UaNodeIds.Union, UaNodeIds.HasSubtype, union.DataTypeId);
        server.AddressSpace.AddReference(UaNodeIds.Structure, UaNodeIds.HasSubtype, root.DataTypeId);
        server.AddressSpace.AddNode(new UaNode(union.BinaryEncodingId, NodeClass.Object, new UaQualifiedName(0, "Default Binary"), new UaLocalizedText("Default Binary")));
        server.AddressSpace.AddNode(new UaNode(root.BinaryEncodingId, NodeClass.Object, new UaQualifiedName(0, "Default Binary"), new UaLocalizedText("Default Binary")));
        server.AddressSpace.AddReference(union.DataTypeId, UaNodeIds.HasEncoding, union.BinaryEncodingId);
        server.AddressSpace.AddReference(root.DataTypeId, UaNodeIds.HasEncoding, root.BinaryEncodingId);
        var original = new UaStructureValue(root) { ["Choice"] = new UaStructureValue(union) { ["Number"] = ulong.MaxValue } };
        server.AddressSpace.AddNode(new UaNode(ValueId, NodeClass.Variable, new UaQualifiedName(1, "Value"), new UaLocalizedText("Value"),
            root.DataTypeId, new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, registry.Encode(original))), writable: true));
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        using var loader = new UaComplexTypeLoader(client);
        Assert.Throws<InvalidOperationException>(() => loader.ExportNodeSet());
        Assert.Throws<InvalidOperationException>(() => loader.ExportBinaryModel());
        var discovered = await loader.LoadAsync(root.DataTypeId, timeout.Token);
        Assert.That(discovered.Kind, Is.EqualTo(UaTypeKind.OptionalStructure));
        Assert.That(discovered.NamespaceUri, Is.EqualTo(server.ApplicationUri));
        var read = await client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { new ReadValueId { NodeId = ValueId, AttributeId = UaAttributeIds.Value } }
        }, timeout.Token);
        var value = loader.Registry.Decode((UaExtensionObject)read.Results![0].Value!.Value.Value!)!;
        var choice = (UaStructureValue)value["Choice"]!;
        Assert.That(choice["Number"], Is.EqualTo(ulong.MaxValue));
        Assert.That(value.IsPresent(1), Is.False);
        choice["Text"] = "updated";
        value["Note"] = null;
        var written = await client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[] { new WriteValue { NodeId = ValueId, AttributeId = UaAttributeIds.Value,
                Value = new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, loader.Registry.Encode(value))) } }
        }, timeout.Token);
        Assert.That(written.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Assert.That(server.AddressSpace.TryGetNode(ValueId, out var node), Is.True);
        var stored = registry.Decode((UaExtensionObject)node!.Read(UaAttributeIds.Value).Value!.Value.Value!)!;
        Assert.That(((UaStructureValue)stored["Choice"]!)["Text"], Is.EqualTo("updated"));
        Assert.That(((UaStructureValue)stored["Choice"]!).UnionSwitch, Is.EqualTo(1));
        Assert.That(stored.IsPresent(1), Is.True);
        Assert.That(stored["Note"], Is.Null);
        var snapshot = loader.Registry.GetDescriptors();
        var exported = loader.ExportNodeSet(cancellationToken: timeout.Token);
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(UaNodeId).Assembly.Location).Distinct(StringComparer.OrdinalIgnoreCase).Select(path => MetadataReference.CreateFromFile(path));
        var compilation = CSharpCompilation.Create("OnlineExportConsumer", references: references,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { new UaModelGenerator().AsSourceGenerator() },
            new[] { new GeneratorInput("Online.NodeSet2.xml", Encoding.UTF8.GetString(exported)) });
        driver.RunGeneratorsAndUpdateCompilation(compilation, out var generated, out var diagnostics);
        Assert.That(diagnostics, Is.Empty);
        Assert.That(generated.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);
        Assert.That(generated.GetTypeByMetadataName("TGateway.OpcUa.Models.OnlineModel+SampleValue")!.GetMembers("HasNote"), Has.Length.EqualTo(1));
        Assert.That(generated.GetTypeByMetadataName("TGateway.OpcUa.Models.OnlineModel")!.GetMembers("EncodeChoice"), Has.Length.EqualTo(1));
        var package = loader.ExportBinaryModel(cancellationToken: timeout.Token);
        var dictionary = package.Dictionaries[server.ApplicationUri].ToArray();
        var packageNodeSet = package.NodeSets[server.ApplicationUri].ToArray();
        GeneratorDriver binaryDriver = CSharpGeneratorDriver.Create(new[] { new UaModelGenerator().AsSourceGenerator() },
            new[] { new GeneratorInput("Online.NodeSet2.xml", Encoding.UTF8.GetString(packageNodeSet)),
                new GeneratorInput("Online.bsd", Encoding.UTF8.GetString(dictionary)) });
        binaryDriver.RunGeneratorsAndUpdateCompilation(compilation, out var binaryGenerated, out var binaryDiagnostics);
        Assert.That(binaryDiagnostics, Is.Empty);
        Assert.That(binaryGenerated.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);
        Assert.That(binaryGenerated.GetTypeByMetadataName("TGateway.OpcUa.Models.OnlineModel+SampleValue")!.GetMembers("HasNote"), Has.Length.EqualTo(1));
        loader.Invalidate();
        Assert.That(loader.Registry.GetDescriptors(), Is.Empty);
        Assert.That(snapshot.Select(item => item.DataTypeId), Is.EquivalentTo(new[] { ChoiceTypeId, SampleTypeId }));
        Assert.Throws<InvalidOperationException>(() => loader.ExportNodeSet());
        Assert.Throws<InvalidOperationException>(() => loader.ExportBinaryModel());
        Assert.That(package.Dictionaries[server.ApplicationUri].ToArray(), Is.EqualTo(dictionary));
        Assert.That(Assert.Throws<UaException>(() => loader.Registry.Encode(value))!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        await loader.LoadAsync(root.DataTypeId, timeout.Token);
        Assert.That(loader.ExportNodeSet(cancellationToken: timeout.Token), Is.EqualTo(exported));
        Assert.That(loader.ExportBinaryModel(cancellationToken: timeout.Token).NodeSets[server.ApplicationUri].ToArray(), Is.EqualTo(packageNodeSet));
        Assert.That(loader.ExportBinaryModel(cancellationToken: timeout.Token).Dictionaries[server.ApplicationUri].ToArray(), Is.EqualTo(dictionary));
        Assert.That(loader.Registry.GetDescriptors().Single(item => item.DataTypeId == root.DataTypeId), Is.Not.SameAs(discovered));
    }
}
