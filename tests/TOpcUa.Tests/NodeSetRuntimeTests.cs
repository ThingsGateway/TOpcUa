using System;
using System.Collections.Generic;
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
/// 运行时 NodeSet 经公开装卸入口验证 URI 映射、模型所有权、依赖、原子性和真实类型发现。
/// </summary>
public sealed class NodeSetRuntimeTests
{
    /// <summary>
    /// 两个源模型使用稳定 URI，源索引故意不同于目标服务器的应用索引。
    /// </summary>
    private const string ModelUri = "urn:test:runtime:nodeset", DerivedUri = "urn:test:runtime:derived";

    /// <summary>标准字典类型及系统根允许完整模型原子安装，字典描述关系可被真实浏览。</summary>
    [Test]
    public void TypeDictionaryModelInstallsWithStandardTypesAndContainers()
    {
        var space = new UaAddressSpace("urn:dictionary:host");
        var document = UaNodeSet.Parse(TOpcUa.TransportBenchmarks.ModelContract.NodeSetFor("ModelOptionalStructure"));
        var result = space.InstallNodeSets(new[] { document });
        Assert.That(result.Version, Is.GreaterThan(0));
        var model = space.GetNodeSetModels().Single();
        var dictionary = model.Nodes.Single(id => id.NumericIdentifier == 5000);
        Assert.That(space.TryGetNode(dictionary, out var node), Is.True);
        Assert.That(node!.TypeDefinition, Is.EqualTo(UaNodeIds.DataTypeDictionaryType));
        Assert.That(node.Read(UaAttributeIds.Value).Value!.Value.Value, Is.TypeOf<byte[]>().And.Not.Empty);
        var dictionaries = space.Browse(new BrowseDescription
        {
            NodeId = UaNodeIds.OPCBinarySchemaTypeSystem,
            ReferenceTypeId = UaNodeIds.HasComponent,
            BrowseDirection = BrowseDirection.Forward
        });
        Assert.That(dictionaries.Select(item => item.NodeId.NodeId), Does.Contain(dictionary));
        var descriptions = space.Browse(new BrowseDescription
        {
            NodeId = dictionary,
            ReferenceTypeId = UaNodeIds.HasComponent,
            BrowseDirection = BrowseDirection.Forward
        });
        Assert.That(descriptions, Is.Not.Empty);
        foreach (var description in descriptions)
        {
            Assert.That(space.TryGetNode(description.NodeId.NodeId, out var child), Is.True);
            Assert.That(child!.TypeDefinition, Is.EqualTo(UaNodeIds.DataTypeDescriptionType));
        }
    }

    /// <summary>
    /// 所有八类节点、正反重复引用及基础属性均从实际 XML 绑定，源缓冲修改不能改变已解析文档。
    /// </summary>
    [Test]
    public void EveryNodeClassBindsUrisReferencesAndValuesWithoutBorrowingInput()
    {
        var input = Encoding.UTF8.GetBytes(Document());
        var document = UaNodeSet.Parse(input);
        Array.Fill(input, (byte)'!');
        var space = new UaAddressSpace("urn:host");
        var result = space.InstallNodeSets(new[] { document });
        Assert.That(result.Version, Is.EqualTo(1));
        var model = space.GetNodeSetModels().Single();
        Assert.That(model.ModelUri, Is.EqualTo(ModelUri));
        Assert.That(model.Version, Is.EqualTo("1.0"));
        Assert.That(model.Nodes, Has.Count.EqualTo(10));
        var id = new UaNodeId("Value", 2);
        Assert.That(space.TryGetNode(id, out var variable), Is.True);
        Assert.That(variable!.BrowseName, Is.EqualTo(new UaQualifiedName(2, "Value")));
        Assert.That(variable.DataType, Is.EqualTo(UaNodeIds.Int32));
        Assert.That(variable.Read(UaAttributeIds.Value).Value!.Value.GetInt32(), Is.EqualTo(7));
        Assert.That(variable.Read(UaAttributeIds.AccessLevel).Value!.Value.GetByte(),
            Is.EqualTo((byte)(AccessLevelType.CurrentRead | AccessLevelType.CurrentWrite)));
        Assert.That(variable.Write(new UaDataValue(UaVariant.FromInt32(8)), DateTime.UtcNow), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(variable.Read(UaAttributeIds.Value).Value!.Value.GetInt32(), Is.EqualTo(8));
        Assert.That(variable.DisplayName, Is.EqualTo(new UaLocalizedText("Value Display", "en")));
        Assert.That(space.Browse(new BrowseDescription
        {
            NodeId = new UaNodeId("Folder", 2),
            ReferenceTypeId = UaNodeIds.HasComponent,
            BrowseDirection = BrowseDirection.Forward
        }).Select(item => item.NodeId.NodeId), Is.EqualTo(new[] { id }));
        var expected = new[] { NodeClass.Object, NodeClass.Variable, NodeClass.Method, NodeClass.ObjectType,
            NodeClass.VariableType, NodeClass.ReferenceType, NodeClass.DataType, NodeClass.View };
        Assert.That(model.Nodes.Select(nodeId => { space.TryGetNode(nodeId, out var node); return node!.NodeClass; }).Distinct(),
            Is.EquivalentTo(expected));
        var namespaces = Namespaces(space);
        Assert.That(namespaces, Is.EqualTo(new[] { UaBinarySchema.UaNamespaceUri, "urn:host", ModelUri }));
        var other = new UaAddressSpace(ModelUri);
        other.InstallNodeSets(new[] { document });
        Assert.That(other.TryGetNode(new UaNodeId("Value", 1), out var rebound), Is.True);
        Assert.That(rebound!.BrowseName.NamespaceIndex, Is.EqualTo(1));
    }

    /// <summary>
    /// 替换目录保留旧快照并退役旧实例，卸载不删除其它来源节点且不回收稳定命名空间索引。
    /// </summary>
    [Test]
    public void ReplacementAndRemovalPreserveOwnershipAndRetireOldInstances()
    {
        var space = new UaAddressSpace("urn:host");
        space.InstallNodeSets(new[] { UaNodeSet.Parse(Encoding.UTF8.GetBytes(Document())) });
        var originalModel = space.GetNodeSetModels().Single();
        var id = new UaNodeId("Value", 2);
        space.TryGetNode(id, out var original);
        var independent = new UaNode(new UaNodeId("Independent", 1), NodeClass.Variable, new UaQualifiedName(1, "Independent"),
            default, UaNodeIds.UInt32, new UaDataValue(UaVariant.FromUInt32(uint.MaxValue)));
        space.AddNode(independent);
        var result = space.InstallNodeSets(new[] { UaNodeSet.Parse(Encoding.UTF8.GetBytes(Document("2.0", 9))) });
        Assert.That(result.Version, Is.EqualTo(2));
        Assert.That(originalModel.Version, Is.EqualTo("1.0"));
        Assert.That(space.GetNodeSetModels().Single().Version, Is.EqualTo("2.0"));
        Assert.That(original!.Read(UaAttributeIds.Value).StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        Assert.That(space.TryGetNode(id, out var replacement), Is.True);
        Assert.That(replacement!.Read(UaAttributeIds.Value).Value!.Value.GetInt32(), Is.EqualTo(9));
        var namespaces = Namespaces(space);
        Assert.That(space.RemoveNodeSets(new[] { ModelUri }).Version, Is.EqualTo(3));
        Assert.That(space.GetNodeSetModels(), Is.Empty);
        Assert.That(space.TryGetNode(id, out _), Is.False);
        Assert.That(replacement.Read(UaAttributeIds.Value).StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        Assert.That(Namespaces(space), Is.EqualTo(namespaces));
        Assert.That(space.TryGetNode(independent.NodeId, out var current), Is.True);
        Assert.That(current, Is.SameAs(independent));
        Assert.That(current!.Read(UaAttributeIds.Value).Value!.Value.GetUInt32(), Is.EqualTo(uint.MaxValue));
        space.InstallNodeSets(new[] { UaNodeSet.Parse(Encoding.UTF8.GetBytes(Document())) });
        Assert.That(Namespaces(space), Is.EqualTo(namespaces));
    }

    /// <summary>
    /// 后部关系失败不能泄漏 URI、模型目录、节点或版本；修复输入后同一空间可正常安装。
    /// </summary>
    [Test]
    public void FailedImportsDoNotLeakDirectoriesAndRecoverOnTheSameSpace()
    {
        var space = new UaAddressSpace("urn:host");
        var before = Namespaces(space);
        var invalid = Document().Replace("<Reference ReferenceType=\"Organizes\" IsForward=\"false\">ObjectsFolder</Reference>",
            "<Reference ReferenceType=\"Organizes\" IsForward=\"false\">ns=1;s=Missing</Reference>", StringComparison.Ordinal);
        Assert.That(invalid, Is.Not.EqualTo(Document()));
        Assert.Throws<UaException>(() => space.InstallNodeSets(new[] { UaNodeSet.Parse(Encoding.UTF8.GetBytes(invalid)) }));
        Assert.That(space.GetNodeSetModels(), Is.Empty);
        Assert.That(Namespaces(space), Is.EqualTo(before));
        Assert.That(space.ModelVersion, Is.Zero);
        Assert.That(space.TryGetNode(new UaNodeId("Value", 2), out _), Is.False);
        Assert.That(space.InstallNodeSets(new[] { UaNodeSet.Parse(Encoding.UTF8.GetBytes(Document())) }).Version, Is.EqualTo(1));
        Assert.That(space.TryGetNode(new UaNodeId("Value", 2), out var value), Is.True);
        Assert.That(value!.Read(UaAttributeIds.Value).Value!.Value.GetInt32(), Is.EqualTo(7));
    }

    /// <summary>
    /// 跨文档父类型按实际身份发现，即使派生文档先出现也保留完整字段；单独替换或卸载被依赖模型必须拒绝。
    /// </summary>
    [Test]
    public async Task CrossDocumentInheritanceAndDependenciesUseOneCommittedGraph()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = new UaServer("urn:host");
        var baseDocument = UaNodeSet.Parse(Encoding.UTF8.GetBytes(Document()));
        var derived = UaNodeSet.Parse(Encoding.UTF8.GetBytes(DerivedDocument()));
        server.AddressSpace.InstallNodeSets(new[] { derived, baseDocument });
        var derivedIndex = Array.IndexOf(Namespaces(server.AddressSpace), DerivedUri);
        var id = new UaNodeId("Derived", checked((ushort)derivedIndex));
        server.AddressSpace.TryGetNode(id, out var node);
        var definition = (StructureDefinition)UaMessageEncoding.DecodeExtension((UaExtensionObject)node!
            .Read(UaAttributeIds.DataTypeDefinition).Value!.Value.Value!)!;
        Assert.That(definition.Fields!.Select(field => field.Name), Is.EqualTo(new[] { "Number", "Extra" }));
        Assert.That(Assert.Throws<UaException>(() => server.AddressSpace.RemoveNodeSets(new[] { ModelUri }))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadInvalidState));
        Assert.That(Assert.Throws<UaException>(() => server.AddressSpace.InstallNodeSets(new[] { baseDocument }))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadInvalidState));
        Assert.That(server.AddressSpace.ModelVersion, Is.EqualTo(1));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        using var loader = new UaComplexTypeLoader(client);
        var discovered = await loader.LoadAsync(id, timeout.Token);
        Assert.That(discovered.Fields.Select(field => field.Name), Is.EqualTo(new[] { "Number", "Extra" }));
        var encoded = loader.Registry.Encode(new UaStructureValue(discovered) { ["Number"] = 7, ["Extra"] = long.MaxValue });
        Assert.That(encoded.Body, Is.EqualTo(new byte[] { 7, 0, 0, 0, 255, 255, 255, 255, 255, 255, 255, 127 }));
        var baselineVersion = server.AddressSpace.ModelVersion;
        Assert.That(server.AddressSpace.RemoveNodeSets(new[] { ModelUri, DerivedUri }).Version, Is.EqualTo(baselineVersion + 1));
        Assert.That(server.AddressSpace.GetNodeSetModels(), Is.Empty);
    }

    /// <summary>
    /// 手工节点对已装载类型的真实引用也参与卸载保护，移除该消费者后才能释放模型。
    /// </summary>
    [Test]
    public void UnregisteredConsumersPreventModelRemovalUntilTheyAreRetired()
    {
        var space = new UaAddressSpace("urn:host");
        space.InstallNodeSets(new[] { UaNodeSet.Parse(Encoding.UTF8.GetBytes(Document())) });
        var consumer = new UaNode(new UaNodeId("External", 1), NodeClass.Variable, new UaQualifiedName(1, "External"),
            default, new UaNodeId("Pair", 2));
        space.AddNode(consumer);
        Assert.That(Assert.Throws<UaException>(() => space.RemoveNodeSets(new[] { ModelUri }))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadInvalidState));
        Assert.That(space.TryGetNode(new UaNodeId("Pair", 2), out _), Is.True);
        Assert.That(space.ModelVersion, Is.EqualTo(1));
        Assert.That(space.DeleteNode(new DeleteNodesItem { NodeId = consumer.NodeId, DeleteTargetReferences = true }), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(space.ModelVersion, Is.EqualTo(2));
        Assert.That(space.RemoveNodeSets(new[] { ModelUri }).Version, Is.EqualTo(3));
    }

    /// <summary>
    /// 模型节点被明确删除后，宿主同身份创建的新实例不再属于旧模型，卸载不能将其误删。
    /// </summary>
    [Test]
    public void RemovalPreservesManuallyReusedIdentifiersAndReplacementRefusesToStealThem()
    {
        var space = new UaAddressSpace("urn:host");
        var document = UaNodeSet.Parse(Encoding.UTF8.GetBytes(Document()));
        space.InstallNodeSets(new[] { document });
        var id = new UaNodeId("Value", 2);
        Assert.That(space.DeleteNode(new DeleteNodesItem { NodeId = id, DeleteTargetReferences = true }), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(space.ModelVersion, Is.EqualTo(2));
        var manual = new UaNode(id, NodeClass.Variable, new UaQualifiedName(2, "Manual"), default,
            UaNodeIds.UInt32, new UaDataValue(UaVariant.FromUInt32(123)));
        space.AddNode(manual);
        Assert.That(Assert.Throws<UaException>(() => space.InstallNodeSets(new[] { document }))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadNodeIdExists));
        Assert.That(space.ModelVersion, Is.EqualTo(2));
        Assert.That(space.RemoveNodeSets(new[] { ModelUri }).Version, Is.EqualTo(3));
        Assert.That(space.TryGetNode(id, out var retained), Is.True);
        Assert.That(retained, Is.SameAs(manual));
        Assert.That(retained!.Read(UaAttributeIds.Value).Value!.Value.GetUInt32(), Is.EqualTo(123));
        Assert.That(space.GetNodeSetModels(), Is.Empty);
    }

    /// <summary>
    /// DTD、深度、节点数量、重复目录和错误根在公开解析边界拒绝，取消与枚举异常不启动事务。
    /// </summary>
    [Test]
    public void QuotasCancellationAndSourceFailuresLeaveTheModelUntouched()
    {
        var bytes = Encoding.UTF8.GetBytes(Document());
        var exact = new UaEncodingLimits(maxMessageLength: bytes.Length, maxByteStringLength: bytes.Length);
        var document = UaNodeSet.Parse(bytes, exact);
        Assert.That(Assert.Throws<UaException>(() => UaNodeSet.Parse(bytes, new UaEncodingLimits(bytes.Length - 1, bytes.Length - 1)))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(Assert.Throws<UaException>(() => UaNodeSet.Parse(bytes, new UaEncodingLimits(maxDepth: 2)))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(Assert.Throws<UaException>(() => UaNodeSet.Parse(bytes, new UaEncodingLimits(maxArrayLength: 9)))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(Assert.Throws<UaException>(() => UaNodeSet.Parse(Encoding.UTF8.GetBytes("<!DOCTYPE UANodeSet [<!ENTITY x 'expanded'>]>" + Document())))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadDecodingError));
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        var space = new UaAddressSpace("urn:host");
        Assert.Throws<OperationCanceledException>(() => space.InstallNodeSets(new[] { document }, canceled.Token));
        Assert.Throws<InvalidOperationException>(() => space.InstallNodeSets(FailingSource(document)));
        Assert.That(space.ModelVersion, Is.Zero);
        Assert.That(space.GetNodeSetModels(), Is.Empty);
        Assert.That(Namespaces(space), Has.Length.EqualTo(2));
        Assert.That(space.InstallNodeSets(new[] { document }).Version, Is.EqualTo(1));
    }

    /// <summary>
    /// 标量、矩阵和已知 ExtensionObject 中的身份统一重绑定，未声明写能力的变量保持只读。
    /// </summary>
    [Test]
    public void XmlValuesRemapNestedIdentitiesAndKeepMatrixShapes()
    {
        var extra = $$"""
            <UAVariable NodeId="ns=1;s=Node" BrowseName="1:Node" DataType="NodeId"><Value>
              <uax:NodeId><uax:Identifier>ns=1;s=Folder</uax:Identifier></uax:NodeId>
            </Value></UAVariable>
            <UAVariable NodeId="ns=1;s=Name" BrowseName="1:Name" DataType="QualifiedName"><Value>
              <uax:QualifiedName><uax:NamespaceIndex>1</uax:NamespaceIndex><uax:Name>Qualified</uax:Name></uax:QualifiedName>
            </Value></UAVariable>
            <UAVariable NodeId="ns=1;s=Matrix" BrowseName="1:Matrix" DataType="Int32" ValueRank="2" ArrayDimensions="2,2"><Value>
              <uax:ListOfInt32><uax:Int32>1</uax:Int32><uax:Int32>2</uax:Int32><uax:Int32>3</uax:Int32><uax:Int32>4</uax:Int32></uax:ListOfInt32>
            </Value></UAVariable>
            <UAVariable NodeId="ns=1;s=Extension" BrowseName="1:Extension" DataType="BaseDataType"><Value>
              <uax:ExtensionObject><uax:TypeId><uax:Identifier>{{UaXmlEncodingIds.Argument}}</uax:Identifier></uax:TypeId>
                <uax:Body><uax:Argument><uax:Name>DynamicArgument</uax:Name><uax:DataType><uax:Identifier>ns=1;s=Pair</uax:Identifier></uax:DataType>
                  <uax:ValueRank>-1</uax:ValueRank></uax:Argument></uax:Body>
              </uax:ExtensionObject>
            </Value></UAVariable>
            """;
        var space = new UaAddressSpace("urn:host");
        space.InstallNodeSets(new[] { UaNodeSet.Parse(Encoding.UTF8.GetBytes(Document().Replace("</UANodeSet>", extra + "</UANodeSet>", StringComparison.Ordinal))) });
        space.TryGetNode(new UaNodeId("Node", 2), out var node);
        Assert.That(node!.Read(UaAttributeIds.Value).Value!.Value.Value, Is.EqualTo(new UaNodeId("Folder", 2)));
        Assert.That(node.Write(new UaDataValue(new UaVariant(UaBuiltInType.NodeId, UaNodeIds.RootFolder)), DateTime.UtcNow), Is.EqualTo(UaStatusCodes.BadNotWritable));
        space.TryGetNode(new UaNodeId("Name", 2), out var name);
        Assert.That(name!.Read(UaAttributeIds.Value).Value!.Value.Value, Is.EqualTo(new UaQualifiedName(2, "Qualified")));
        space.TryGetNode(new UaNodeId("Matrix", 2), out var matrix);
        var value = matrix!.Read(UaAttributeIds.Value).Value!.Value;
        Assert.That(value.Dimensions, Is.EqualTo(new[] { 2, 2 }));
        Assert.That(value.Value, Is.EqualTo(new[] { 1, 2, 3, 4 }));
        space.TryGetNode(new UaNodeId("Extension", 2), out var extension);
        var argument = (Argument)UaMessageEncoding.DecodeExtension((UaExtensionObject)extension!.Read(UaAttributeIds.Value).Value!.Value.Value!)!;
        Assert.That(argument.DataType, Is.EqualTo(new UaNodeId("Pair", 2)));
        Assert.That(argument.Name, Is.EqualTo("DynamicArgument"));
    }

    /// <summary>
    /// 结构字段的隐式依赖也阻止卸载，但同时替换消费者和被引用类型时按新图接受，不受旧字段残留阻挡。
    /// </summary>
    [Test]
    public void FieldDependenciesProtectRemovalAndAllowAtomicConsumerReplacement()
    {
        var consumer = $$"""
            <UANodeSet xmlns="http://opcfoundation.org/UA/2011/03/UANodeSet.xsd">
              <NamespaceUris><Uri>{{DerivedUri}}</Uri><Uri>{{ModelUri}}</Uri></NamespaceUris>
              <Models><Model ModelUri="{{DerivedUri}}" Version="1.0" /></Models>
              <UADataType NodeId="ns=1;s=Consumer" BrowseName="1:Consumer" IsAbstract="true"><References>
                <Reference ReferenceType="HasSubtype" IsForward="false">Structure</Reference>
              </References><Definition Name="Consumer"><Field Name="Inner" DataType="ns=2;s=Pair" /></Definition></UADataType>
            </UANodeSet>
            """;
        var space = new UaAddressSpace("urn:host");
        space.InstallNodeSets(new[] { UaNodeSet.Parse(Encoding.UTF8.GetBytes(Document())), UaNodeSet.Parse(Encoding.UTF8.GetBytes(consumer)) });
        var before = space.ModelVersion;
        Assert.That(Assert.Throws<UaException>(() => space.RemoveNodeSets(new[] { ModelUri }))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadInvalidState));
        var reduced = XElement.Parse(Document("2.0"));
        reduced.Elements().Where(element => ((string?)element.Attribute("NodeId")) is "ns=1;s=Pair" or "ns=1;s=Pair.Binary").Remove();
        var replacement = UaNodeSet.Parse(Encoding.UTF8.GetBytes(reduced.ToString()));
        Assert.That(Assert.Throws<UaException>(() => space.InstallNodeSets(new[] { replacement }))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadInvalidState));
        Assert.That(space.ModelVersion, Is.EqualTo(before));
        Assert.That(space.TryGetNode(new UaNodeId("Pair", 2), out var original), Is.True);
        var rebuilt = UaNodeSet.Parse(Encoding.UTF8.GetBytes(consumer.Replace("DataType=\"ns=2;s=Pair\"", "DataType=\"Int32\"", StringComparison.Ordinal)));
        Assert.That(space.InstallNodeSets(new[] { replacement, rebuilt }).Version, Is.EqualTo(before + 1));
        Assert.That(original!.Read(UaAttributeIds.DataTypeDefinition).StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        Assert.That(space.RemoveNodeSets(new[] { ModelUri, DerivedUri }).Version, Is.EqualTo(before + 2));
    }

    /// <summary>
    /// 已知 Binary 的继承身份、内联引用数组和嵌套 Variant 由生成字段映射，业务 XML 的同名元素完全不参与映射。
    /// </summary>
    [Test]
    public void GeneratedBinaryMappingTraversesInheritedFieldsAndPreservesOpaqueXml()
    {
        var source = new VariableNode
        {
            NodeId = new UaNodeId("Value", 1),
            NodeClass = NodeClass.Variable,
            BrowseName = new UaQualifiedName(1, "Source"),
            DataType = new UaNodeId("Pair", 1),
            ValueRank = UaValueRanks.Scalar,
            Value = new UaVariant(UaBuiltInType.NodeId, new[] { new UaNodeId("Folder", 1), UaNodeIds.RootFolder }, true),
            References = new[] { new ReferenceNode { ReferenceTypeId = UaNodeIds.HasComponent,
                TargetId = new UaExpandedNodeId(new UaNodeId("Value", 1)) } }
        };
        var encoded = UaMessageEncoding.EncodeExtension(source);
        var extra = $$"""
            <UAVariable NodeId="ns=1;s=Binary" BrowseName="1:Binary" DataType="BaseDataType"><Value>
              <uax:ExtensionObject><uax:TypeId><uax:Identifier>{{encoded.EncodingId}}</uax:Identifier></uax:TypeId>
                <uax:Body><uax:ByteString>{{Convert.ToBase64String(encoded.Body!)}}</uax:ByteString></uax:Body>
              </uax:ExtensionObject>
            </Value></UAVariable>
            <UAVariable NodeId="ns=1;s=Xml" BrowseName="1:Xml" DataType="XmlElement"><Value>
              <uax:XmlElement><Payload xmlns="urn:business"><uax:Identifier>not-an-identity</uax:Identifier>
                <uax:NamespaceIndex>65535</uax:NamespaceIndex></Payload></uax:XmlElement>
            </Value></UAVariable>
            <UAVariable NodeId="ns=1;s=UnknownXml" BrowseName="1:UnknownXml" DataType="BaseDataType"><Value>
              <uax:ExtensionObject><uax:TypeId><uax:Identifier>ns=1;s=Unknown.Xml</uax:Identifier></uax:TypeId>
                <uax:Body><Payload xmlns="urn:business"><uax:Identifier>not-an-identity</uax:Identifier></Payload></uax:Body>
              </uax:ExtensionObject>
            </Value></UAVariable>
            """;
        var space = new UaAddressSpace("urn:host");
        space.InstallNodeSets(new[] { UaNodeSet.Parse(Encoding.UTF8.GetBytes(Document().Replace("</UANodeSet>", extra + "</UANodeSet>", StringComparison.Ordinal))) });
        space.TryGetNode(new UaNodeId("Binary", 2), out var node);
        var rebound = (VariableNode)UaMessageEncoding.DecodeExtension((UaExtensionObject)node!.Read(UaAttributeIds.Value).Value!.Value.Value!)!;
        Assert.That(rebound.NodeId, Is.EqualTo(new UaNodeId("Value", 2)));
        Assert.That(rebound.BrowseName, Is.EqualTo(new UaQualifiedName(2, "Source")));
        Assert.That(rebound.DataType, Is.EqualTo(new UaNodeId("Pair", 2)));
        Assert.That(rebound.Value.Value, Is.EqualTo(new[] { new UaNodeId("Folder", 2), UaNodeIds.RootFolder }));
        Assert.That(rebound.References!.Single().TargetId.NodeId, Is.EqualTo(new UaNodeId("Value", 2)));
        space.TryGetNode(new UaNodeId("Xml", 2), out var xml);
        XNamespace types = UaXmlNames.TypesNamespace;
        var payload = XElement.Parse((string)xml!.Read(UaAttributeIds.Value).Value!.Value.Value!);
        Assert.That(payload.Element(types + "Identifier")!.Value, Is.EqualTo("not-an-identity"));
        Assert.That(payload.Element(types + "NamespaceIndex")!.Value, Is.EqualTo("65535"));
        space.TryGetNode(new UaNodeId("UnknownXml", 2), out var unknown);
        var opaque = (UaExtensionObject)unknown!.Read(UaAttributeIds.Value).Value!.Value.Value!;
        Assert.That(opaque.EncodingId, Is.EqualTo(new UaNodeId("Unknown.Xml", 2)));
        Assert.That(opaque.Encoding, Is.EqualTo(UaExtensionObjectEncodings.Xml));
        Assert.That(XElement.Parse(Encoding.UTF8.GetString(opaque.Body!)).Element(types + "Identifier")!.Value,
            Is.EqualTo("not-an-identity"));
        Assert.That(source.NodeId.NamespaceIndex, Is.EqualTo(1));
        Assert.That(source.DataType.NamespaceIndex, Is.EqualTo(1));
    }

    /// <summary>
    /// 远程引用及 ExpandedNodeId 按服务器 URI 重排，导入后半失败不能提前发布共享 ServerArray。
    /// </summary>
    [Test]
    public void RemoteReferencesAndValuesBindServerUrisWithoutLeakingFailedDirectories()
    {
        var space = new UaAddressSpace("urn:host");
        space.ApplyUpdate(new UaAddressSpaceUpdate(addedReferences: new[]
        {
            new UaModelReference(UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, new UaNodeId("Existing"))
            { TargetServerUri = "urn:existing-server", TargetNamespaceUri = "urn:existing-schema" }
        }));
        var original = space.ModelVersion;
        var document = Document().Replace("<Models>", "<ServerUris><Uri>urn:remote-server</Uri></ServerUris><Models>", StringComparison.Ordinal)
            .Replace("<Reference ReferenceType=\"HasComponent\">ns=1;s=Value</Reference>",
                "<Reference ReferenceType=\"HasComponent\">ns=1;s=Value</Reference><Reference ReferenceType=\"Organizes\" IsForward=\"false\">svr=1;nsu=urn:remote-schema;s=Remote</Reference>", StringComparison.Ordinal)
            .Replace("</UANodeSet>", """
                <UAVariable NodeId="ns=1;s=RemoteValue" BrowseName="1:RemoteValue" DataType="ExpandedNodeId"><Value>
                  <uax:ExpandedNodeId><uax:Identifier>svr=1;nsu=urn:remote-schema;s=Remote</uax:Identifier></uax:ExpandedNodeId>
                </Value></UAVariable></UANodeSet>
                """, StringComparison.Ordinal);
        var broken = document.Replace("<Reference ReferenceType=\"HasComponent\">ns=1;s=Value</Reference>",
            "<Reference ReferenceType=\"HasComponent\">ns=1;s=Missing</Reference>", StringComparison.Ordinal);
        Assert.That(Assert.Throws<UaException>(() => space.InstallNodeSets(new[] { UaNodeSet.Parse(Encoding.UTF8.GetBytes(broken)) }))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadTargetNodeIdInvalid));
        space.TryGetNode(UaNodeIds.ServerArray, out var serverArray);
        Assert.That(serverArray!.Read(UaAttributeIds.Value).Value!.Value.Value, Is.EqualTo(new[] { "urn:host", "urn:existing-server" }));
        Assert.That(space.ModelVersion, Is.EqualTo(original));
        Assert.That(space.InstallNodeSets(new[] { UaNodeSet.Parse(Encoding.UTF8.GetBytes(document)) }).Version, Is.EqualTo(original + 1));
        Assert.That(serverArray.Read(UaAttributeIds.Value).Value!.Value.Value,
            Is.EqualTo(new[] { "urn:host", "urn:existing-server", "urn:remote-server" }));
        var remote = space.Browse(new BrowseDescription
        {
            NodeId = new UaNodeId("Folder", 2),
            ReferenceTypeId = UaNodeIds.Organizes,
            BrowseDirection = BrowseDirection.Inverse,
            ResultMask = UaBrowseResultMasks.All
        }).Single(item => item.NodeId.ServerIndex != 0);
        Assert.That(remote.NodeId, Is.EqualTo(new UaExpandedNodeId(new UaNodeId("Remote"), "urn:remote-schema", 2)));
        Assert.That(remote.IsForward, Is.False);
        space.TryGetNode(new UaNodeId("RemoteValue", 2), out var value);
        Assert.That(value!.Read(UaAttributeIds.Value).Value!.Value.Value, Is.EqualTo(remote.NodeId));
        Assert.That(space.RemoveNodeSets(new[] { ModelUri }).Version, Is.EqualTo(original + 2));
        Assert.That(serverArray.Read(UaAttributeIds.Value).Value!.Value.Value,
            Is.EqualTo(new[] { "urn:host", "urn:existing-server", "urn:remote-server" }));
    }

    /// <summary>
    /// NodeSet 的 AllowSubTypes 与可选存在位使用不同结构种类，继承时不把前者误解释成缺失字段。
    /// </summary>
    [TestCase(false, TestName = "NodeSet_SubtypedFieldUsesSubtypeFlag")]
    [TestCase(true, TestName = "NodeSet_OptionalFieldUsesPresenceFlag")]
    public void FieldKindsAndEmptyDerivedDefinitionsPreserveInheritedLayouts(bool optional)
    {
        var baseText = Document().Replace("DataType=\"Int32\" /></Definition>",
            optional ? "DataType=\"Int32\" IsOptional=\"true\" /></Definition>" : "DataType=\"Int32\" AllowSubTypes=\"true\" /></Definition>", StringComparison.Ordinal);
        var derived = DerivedDocument().Replace("<Definition Name=\"Derived\"><Field Name=\"Extra\" DataType=\"Int64\" /></Definition>", string.Empty, StringComparison.Ordinal);
        var space = new UaAddressSpace("urn:host");
        space.InstallNodeSets(new[] { UaNodeSet.Parse(Encoding.UTF8.GetBytes(baseText)), UaNodeSet.Parse(Encoding.UTF8.GetBytes(derived)) });
        space.TryGetNode(new UaNodeId("Derived", 3), out var node);
        var definition = (StructureDefinition)UaMessageEncoding.DecodeExtension((UaExtensionObject)node!.Read(UaAttributeIds.DataTypeDefinition).Value!.Value.Value!)!;
        Assert.That(definition.StructureType, Is.EqualTo(optional ? StructureType.StructureWithOptionalFields : StructureType.StructureWithSubtypedValues));
        Assert.That(definition.Fields!.Select(field => field.Name), Is.EqualTo(new[] { "Number" }));
        Assert.That(definition.Fields!.Single().IsOptional, Is.True);
        Assert.That(definition.BaseDataType, Is.EqualTo(new UaNodeId("Pair", 2)));
    }

    /// <summary>没有结构定义的根类型保留缺省属性，使客户端能够按编码描述发现旧式字典。</summary>
    [Test]
    public void MissingRootDefinitionRemainsAbsentForDictionaryDiscovery()
    {
        var document = XDocument.Parse(Document());
        var type = document.Root!.Elements().Single(item => item.Name.LocalName == "UADataType"
            && (string?)item.Attribute("NodeId") == "ns=1;s=Pair");
        type.Elements().Single(item => item.Name.LocalName == "Definition").Remove();
        var space = new UaAddressSpace("urn:dictionary:host");
        space.InstallNodeSets(new[] { UaNodeSet.Parse(Encoding.UTF8.GetBytes(document.ToString())) });
        Assert.That(space.TryGetNode(new UaNodeId("Pair", 2), out var node), Is.True);
        Assert.That(node!.Read(UaAttributeIds.DataTypeDefinition).Value, Is.Null);
    }

    /// <summary>
    /// 输入身份、类型和值错误在不同阶段拒绝，所有分支均证明目录未泄漏且合法后继输入可安装。
    /// </summary>
    [TestCase("alias", UaStatusCodes.BadDecodingError, TestName = "NodeSet_DuplicateAliasRollsBack")]
    [TestCase("cycle", UaStatusCodes.BadDecodingError, TestName = "NodeSet_AliasCycleRollsBack")]
    [TestCase("node", UaStatusCodes.BadNodeIdExists, TestName = "NodeSet_DuplicateNodeRollsBack")]
    [TestCase("value", UaStatusCodes.BadTypeMismatch, TestName = "NodeSet_WrongValueTypeRollsBack")]
    [TestCase("field", UaStatusCodes.BadDataTypeIdUnknown, TestName = "NodeSet_MissingFieldTypeRollsBack")]
    [TestCase("dependency", UaStatusCodes.BadInvalidState, TestName = "NodeSet_MissingDependencyRollsBack")]
    [TestCase("root", UaStatusCodes.BadDecodingError, TestName = "NodeSet_WrongRootNamespaceRollsBack")]
    public void InvalidPartitionsPreserveTheOriginalGraph(string partition, uint status)
    {
        var original = Document();
        var invalid = partition switch
        {
            "alias" => original.Replace("</Aliases>", "<Alias Alias=\"ValueType\">i=7</Alias></Aliases>", StringComparison.Ordinal),
            "cycle" => original.Replace("<Alias Alias=\"ValueType\">i=6</Alias>", "<Alias Alias=\"ValueType\">ValueType</Alias>", StringComparison.Ordinal),
            "node" => original.Replace("</UANodeSet>", "<UAObject NodeId=\"ns=1;s=Value\" BrowseName=\"1:Duplicate\" /></UANodeSet>", StringComparison.Ordinal),
            "value" => original.Replace("uax:Int32", "uax:Int64", StringComparison.Ordinal),
            "field" => original.Replace("Field Name=\"Number\" DataType=\"Int32\"", "Field Name=\"Number\" DataType=\"ns=1;s=Missing\"", StringComparison.Ordinal),
            "dependency" => original.Replace("Version=\"1.0\" />", "Version=\"1.0\"><RequiredModel ModelUri=\"urn:missing\" /></Model>", StringComparison.Ordinal),
            _ => original.Replace(UaNodeSetExporter.NodeSetNamespace, "urn:wrong", StringComparison.Ordinal)
        };
        Assert.That(invalid, Is.Not.EqualTo(original));
        var space = new UaAddressSpace("urn:host");
        var exception = Assert.Throws<UaException>(() => space.InstallNodeSets(new[] { UaNodeSet.Parse(Encoding.UTF8.GetBytes(invalid)) }));
        Assert.That(exception!.StatusCode, Is.EqualTo(status));
        Assert.That(space.ModelVersion, Is.Zero);
        Assert.That(space.GetNodeSetModels(), Is.Empty);
        Assert.That(Namespaces(space), Has.Length.EqualTo(2));
        Assert.That(space.InstallNodeSets(new[] { UaNodeSet.Parse(Encoding.UTF8.GetBytes(original)) }).Version, Is.EqualTo(1));
        space.TryGetNode(new UaNodeId("Value", 2), out var value);
        Assert.That(value!.Read(UaAttributeIds.Value).Value!.Value.GetInt32(), Is.EqualTo(7));
    }

    /// <summary>
    /// 来源可在已提供第一个完整文档后失败，调用入口必须先取得完整清单再建立暂存模型。
    /// </summary>
    private static IEnumerable<UaNodeSet> FailingSource(UaNodeSet document)
    {
        yield return document;
        throw new InvalidOperationException("The model source failed after its first document.");
    }

    /// <summary>
    /// 通过标准 NamespaceArray 业务值观察目录，不访问地址空间内部字段。
    /// </summary>
    private static string[] Namespaces(UaAddressSpace space)
    {
        space.TryGetNode(UaNodeIds.NamespaceArray, out var node);
        return (string[])node!.Read(UaAttributeIds.Value).Value!.Value.Value!;
    }

    /// <summary>
    /// 一份同时包含八类节点与正反关系的标准 NodeSet2 文档，源索引一固定为本模型。
    /// </summary>
    private static string Document(string version = "1.0", int value = 7) => $$"""
        <UANodeSet xmlns="http://opcfoundation.org/UA/2011/03/UANodeSet.xsd" xmlns:uax="http://opcfoundation.org/UA/2008/02/Types.xsd">
          <NamespaceUris><Uri>{{ModelUri}}</Uri></NamespaceUris>
          <Models><Model ModelUri="{{ModelUri}}" Version="{{version}}" /></Models>
          <Aliases><Alias Alias="ValueType">i=6</Alias></Aliases>
          <UAObject NodeId="ns=1;s=Folder" BrowseName="1:Folder"><References>
            <Reference ReferenceType="Organizes" IsForward="false">ObjectsFolder</Reference>
            <Reference ReferenceType="HasTypeDefinition">FolderType</Reference>
            <Reference ReferenceType="HasComponent">ns=1;s=Value</Reference>
          </References></UAObject>
          <UAVariable NodeId="ns=1;s=Value" BrowseName="1:Value" DataType="ValueType" AccessLevel="3" UserAccessLevel="3">
            <DisplayName Locale="en">Value Display</DisplayName><References>
              <Reference ReferenceType="HasComponent" IsForward="false">ns=1;s=Folder</Reference>
              <Reference ReferenceType="HasTypeDefinition">BaseDataVariableType</Reference>
            </References><Value><uax:Int32>{{value}}</uax:Int32></Value>
          </UAVariable>
          <UADataType NodeId="ns=1;s=Pair" BrowseName="1:Pair"><References>
            <Reference ReferenceType="HasSubtype" IsForward="false">Structure</Reference>
            <Reference ReferenceType="HasEncoding">ns=1;s=Pair.Binary</Reference>
          </References><Definition Name="Pair"><Field Name="Number" DataType="Int32" /></Definition></UADataType>
          <UAObject NodeId="ns=1;s=Pair.Binary" BrowseName="0:Default Binary"><References>
            <Reference ReferenceType="HasEncoding" IsForward="false">ns=1;s=Pair</Reference>
          </References></UAObject>
          <UAObjectType NodeId="ns=1;s=ObjectType" BrowseName="1:ObjectType" />
          <UAVariableType NodeId="ns=1;s=VariableType" BrowseName="1:VariableType" DataType="Int32" />
          <UAReferenceType NodeId="ns=1;s=ReferenceType" BrowseName="1:ReferenceType" Symmetric="true" />
          <UAMethod NodeId="ns=1;s=Method" BrowseName="1:Method" Executable="false" />
          <UAView NodeId="ns=1;s=View" BrowseName="1:View" ContainsNoLoops="true" />
          <UAObject NodeId="ns=1;s=Empty" BrowseName="1:Empty" />
        </UANodeSet>
        """;

    /// <summary>
    /// 派生模型把自身放在索引一、父模型放在索引二，验证同批文档的不同目录正确重绑定。
    /// </summary>
    private static string DerivedDocument() => $$"""
        <UANodeSet xmlns="http://opcfoundation.org/UA/2011/03/UANodeSet.xsd">
          <NamespaceUris><Uri>{{DerivedUri}}</Uri><Uri>{{ModelUri}}</Uri></NamespaceUris>
          <Models><Model ModelUri="{{DerivedUri}}" Version="1.0"><RequiredModel ModelUri="{{ModelUri}}" Version="1.0" /></Model></Models>
          <UADataType NodeId="ns=1;s=Derived" BrowseName="1:Derived"><References>
            <Reference ReferenceType="HasSubtype" IsForward="false">ns=2;s=Pair</Reference>
            <Reference ReferenceType="HasEncoding">ns=1;s=Derived.Binary</Reference>
          </References><Definition Name="Derived"><Field Name="Extra" DataType="Int64" /></Definition></UADataType>
          <UAObject NodeId="ns=1;s=Derived.Binary" BrowseName="0:Default Binary" />
        </UANodeSet>
        """;
}
