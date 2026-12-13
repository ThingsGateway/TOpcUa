using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;

using Union = Opc.Ua.Encoders.Union;

namespace TOpcUa.TransportBenchmarks;

/// <summary>通过官方模型导入器、运行时结构及原生编码器执行同一模型合同。</summary>
internal sealed partial class ReferenceClient
{
    /// <summary>原生执行类型保留字段定义和工厂身份，不借用候选描述器。</summary>
    private Structure[] _modelTypes = Array.Empty<Structure>();

    /// <summary>联合类型四种选择器复用已绑定的字段计划，每次仅创建当前值。</summary>
    private Union[] _modelUnions = Array.Empty<Union>();

    /// <summary>客户端模型缓存保留原生节点，导出与失效均作用于实际定义。</summary>
    private NodeStateCollection? _modelNodes;

    /// <summary>模型上下文复用远端命名空间顺序，但持有本客户端的工厂。</summary>
    private ServiceMessageContext? _modelContext;

    /// <summary>导入导出使用官方系统上下文。</summary>
    private SystemContext? _modelSystemContext;

    /// <summary>真实网络变量及其命名空间在连接时绑定。</summary>
    private NodeId _modelVariable;

    /// <summary>枚举元数据由官方运行时工厂解释，包含未知线值验证。</summary>
    private IEnumeratedType? _modelEnumeration;

    /// <summary>从业务文档建立官方节点和原生运行时类型。</summary>
    private async ValueTask PrepareModelsAsync(string[] namespaces, CancellationToken cancellationToken)
    {
        var index = Array.IndexOf(namespaces, ModelContract.NamespaceUri);
        if (index <= 0) throw new InvalidOperationException("The runtime model namespace is missing.");
        _modelVariable = new NodeId(FanoutContract.OwnedName(ModelContract.RuntimeVariable, _clientIndex), checked((ushort)index));
        _modelContext = CreateModelContext(_discovery!.TransportChannel.MessageContext);
        _modelContext.NamespaceUris = new NamespaceTable(namespaces);
        _modelSystemContext = new SystemContext(new ReferenceTelemetry())
        {
            NamespaceUris = _modelContext.NamespaceUris,
            ServerUris = _modelContext.ServerUris,
            EncodeableFactory = _modelContext.Factory
        };
        if (_workload == "ModelStaticModels")
        {
            if (!ModelContract.Cold) StaticModelCatalog.Register(_modelContext.Factory, _modelVariable.NamespaceIndex);
            return;
        }
        _modelNodes = ImportModel(_modelSystemContext);
        if (!ModelContract.LegacyDictionary) CreateModelTypes();
        if (_workload is "ModelDataTypeDefinition" or "ModelDictionary103" or "ModelExportModel" or "ModelRuntimeValues" or "ModelCacheInvalidation")
            await DiscoverModelAsync(cancellationToken);
    }

    /// <summary>官方导入器处理相同 NodeSet2 文档及其命名空间映射。</summary>
    private NodeStateCollection ImportModel(ISystemContext context)
    {
        using var stream = new MemoryStream(ModelContract.NodeSetFor(_workload), false);
        var nodes = new NodeStateCollection();
        UANodeSet.Read(stream)!.Import(context, nodes, linkParentChild: true);
        if (nodes.OfType<DataTypeState>().Count() != ModelContract.TypeCount) throw new InvalidOperationException("The imported model type count is incorrect.");
        return nodes;
    }

    /// <summary>字段布局和编码身份由官方运行时结构负责，按原生工厂注册完整执行类型。</summary>
    private void CreateModelTypes()
    {
        var ns = _modelVariable.NamespaceIndex;
        var types = new List<Structure>();
        foreach (var number in Enumerable.Range(1001, ModelContract.TypeCount).Select(static value => (uint)value)
            .Where(static value => value is not (1004 or 1005)))
        {
            var node = _modelNodes!.OfType<DataTypeState>().Single(item => item.NodeId == new NodeId(number, ns));
            if (!node.DataTypeDefinition.TryGetValue(out StructureDefinition? definition) || definition == null)
                throw new InvalidOperationException("The model structure definition is missing.");
            var fields = new Dictionary<string, BuiltInType>(StringComparer.Ordinal);
            foreach (var field in definition.Fields)
                fields.Add(field.Name!, field.DataType == DataTypeIds.Int32 ? BuiltInType.Int32
                    : field.DataType == DataTypeIds.String ? BuiltInType.String
                    : field.DataType == DataTypeIds.Double ? BuiltInType.Double
                    : field.DataType.NamespaceIndex != 0 ? BuiltInType.Null : BuiltInType.ExtensionObject);
            var name = new XmlQualifiedName(node.BrowseName.Name!, ModelContract.NamespaceUri);
            var id = new ExpandedNodeId(number, ns);
            var binary = new ExpandedNodeId(number + 1000, ns);
            var xml = new ExpandedNodeId(number + 2000, ns);
            if (definition.StructureType == StructureType.Union)
            {
                _modelUnions = new Union[4];
                for (uint selector = 0; selector < _modelUnions.Length; selector++)
                    _modelUnions[selector] = new Union(name, id, binary, xml, definition, fields, selector);
            }
            types.Add(definition.StructureType == StructureType.Union
                ? new Union(name, id, binary, xml, definition, fields)
                : number == 1002
                ? new StructureWithOptionalFields(name, id, binary, xml, definition, fields)
                : new Structure(name, id, binary, xml, definition, fields));
        }
        var flagsDefinition = new StructureDefinition
        {
            BaseDataType = DataTypeIds.OptionSet,
            StructureType = StructureType.Structure,
            Fields = new[] { new StructureField { Name = "Value", DataType = DataTypeIds.ByteString, ValueRank = ValueRanks.Scalar },
                new StructureField { Name = "ValidBits", DataType = DataTypeIds.ByteString, ValueRank = ValueRanks.Scalar } }
        };
        types.Add(new Structure(new XmlQualifiedName("Flags", ModelContract.NamespaceUri), new ExpandedNodeId(1005u, ns),
            new ExpandedNodeId(2005u, ns), new ExpandedNodeId(3005u, ns), flagsDefinition,
            new Dictionary<string, BuiltInType> { ["Value"] = BuiltInType.ByteString, ["ValidBits"] = BuiltInType.ByteString }));
        var factory = _modelContext!.Factory.Builder;
        foreach (var type in types)
        {
            factory.AddEncodeableType(type);
            // JSON 解码将线编号展开成 URI 身份，与二进制局部索引共用同一个原生类型。
            factory.AddEncodeableType(NodeId.ToExpandedNodeId(type.TypeId.InnerNodeId, _modelContext.NamespaceUris), type);
            factory.AddEncodeableType(NodeId.ToExpandedNodeId(type.BinaryEncodingId.InnerNodeId, _modelContext.NamespaceUris), type);
            factory.AddEncodeableType(NodeId.ToExpandedNodeId(type.XmlEncodingId.InnerNodeId, _modelContext.NamespaceUris), type);
        }
        var enumNode = _modelNodes!.OfType<DataTypeState>().Single(item => item.NodeId == new NodeId(1004u, ns));
        if (!enumNode.DataTypeDefinition.TryGetValue(out EnumDefinition? enumDefinition) || enumDefinition == null)
            throw new InvalidOperationException("The model enumeration definition is missing.");
        _modelEnumeration = new DefaultComplexTypeFactory().Create(ModelContract.NamespaceUri, ns)
            .AddEnumType(new QualifiedName("State", ns), enumDefinition);
        factory.AddEnumeratedType(_modelEnumeration);
        factory.Commit();
        _modelTypes = types.ToArray();
    }

    /// <summary>从真实服务器读取类型定义及其编码引用，缓存失效后必须重新访问网络。</summary>
    private async ValueTask DiscoverModelAsync(CancellationToken cancellationToken)
    {
        var ns = _modelVariable.NamespaceIndex;
        if (ModelContract.LegacyDictionary) await DiscoverDictionaryAsync(cancellationToken);
        var requests = new ReadValueId[ModelContract.TypeCount];
        for (var index = 0; index < requests.Length; index++) requests[index] = new ReadValueId
        {
            NodeId = new NodeId((uint)index + 1001, ns),
            AttributeId = Attributes.DataTypeDefinition
        };
        var response = (ReadResponse)await _discovery!.TransportChannel.SendRequestAsync(new ReadRequest
        {
            RequestHeader = Header(),
            NodesToRead = requests,
            TimestampsToReturn = TimestampsToReturn.Neither
        }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        if (response.Results.Count != requests.Length) throw new InvalidOperationException("The model discovery response is incomplete.");
        for (var index = 0; index < requests.Length; index++)
        {
            if (ModelContract.LegacyDictionary && index != 1 && index != 2 && index != 3 && index != 4) continue;
            Good(response.Results[index].StatusCode);
            var node = _modelNodes!.OfType<DataTypeState>().Single(item => item.NodeId == requests[index].NodeId);
            node.DataTypeDefinition = response.Results[index].WrappedValue.GetExtensionObject();
        }
        var browse = (BrowseResponse)await _discovery.TransportChannel.SendRequestAsync(new BrowseRequest
        {
            RequestHeader = Header(),
            NodesToBrowse = new[] { new BrowseDescription { NodeId = requests[0].NodeId,
                BrowseDirection = BrowseDirection.Forward, ReferenceTypeId = ReferenceTypeIds.HasEncoding, ResultMask = (uint)BrowseResultMask.All } }
        }, cancellationToken);
        Good(browse.ResponseHeader.ServiceResult);
        if (browse.Results.Count != 1 || browse.Results[0].References.Count != 2)
            throw new InvalidOperationException("The discovered model encoding references are incomplete.");
        Good(browse.Results[0].StatusCode);
        CreateModelTypes();
    }

    /// <summary>沿服务器编码、描述和父字典引用读取真实字节，再由官方 BSD 校验器解释字段。</summary>
    private async ValueTask DiscoverDictionaryAsync(CancellationToken cancellationToken)
    {
        var channel = _discovery!.TransportChannel;
        var ns = _modelVariable.NamespaceIndex;
        var current = new NodeId(1001u, ns);
        foreach (var step in new[] { (ReferenceTypeIds.HasEncoding, BrowseDirection.Forward, "Default Binary"),
            (ReferenceTypeIds.HasDescription, BrowseDirection.Forward, "Record"),
            (ReferenceTypeIds.HasComponent, BrowseDirection.Inverse, "RuntimeDictionary") })
        {
            var browsed = (BrowseResponse)await channel.SendRequestAsync(new BrowseRequest
            {
                RequestHeader = Header(),
                NodesToBrowse = new[] { new BrowseDescription { NodeId = current,
                    BrowseDirection = step.Item2, ReferenceTypeId = step.Item1, ResultMask = (uint)BrowseResultMask.All } }
            }, cancellationToken);
            Good(browsed.ResponseHeader.ServiceResult);
            if (browsed.Results.Count != 1) throw new InvalidOperationException("The dictionary discovery response is incomplete.");
            Good(browsed.Results[0].StatusCode);
            var reference = browsed.Results[0].References.ToArray()!.Single(item => item.BrowseName.Name == step.Item3);
            current = ExpandedNodeId.ToNodeId(reference.NodeId, channel.MessageContext.NamespaceUris);
        }
        var read = (ReadResponse)await channel.SendRequestAsync(new ReadRequest
        {
            RequestHeader = Header(),
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { new ReadValueId { NodeId = current, AttributeId = Attributes.Value } }
        }, cancellationToken);
        Good(read.ResponseHeader.ServiceResult);
        if (read.Results.Count != 1) throw new InvalidOperationException("The dictionary read response is incomplete.");
        Good(read.Results[0].StatusCode);
        var validator = new Opc.Ua.Schema.Binary.BinarySchemaValidator();
        using var stream = new MemoryStream(read.Results[0].WrappedValue.GetByteString().ToArray(), false);
        validator.Validate(stream);
        if (validator.ValidatedDescriptions.Count != ModelContract.TypeCount - 3)
            throw new InvalidOperationException("The online dictionary type count is incorrect.");
        foreach (var description in validator.ValidatedDescriptions.OfType<Opc.Ua.Schema.Binary.StructuredType>())
        {
            var node = _modelNodes!.OfType<DataTypeState>().Single(item => item.BrowseName.Name == description.Name);
            var fields = new List<StructureField>();
            foreach (var field in description.Field!)
            {
                if (description.Field.Any(item => item.LengthField == field.Name)) continue;
                fields.Add(new StructureField
                {
                    Name = field.Name,
                    DataType = field.TypeName!.Name switch
                    {
                        "Int32" => DataTypeIds.Int32,
                        "String" => DataTypeIds.String,
                        "Double" => DataTypeIds.Double,
                        _ => throw new InvalidOperationException("The dictionary contains an unexpected field type.")
                    },
                    ValueRank = string.IsNullOrEmpty(field.LengthField) ? ValueRanks.Scalar : ValueRanks.OneDimension
                });
            }
            node.DataTypeDefinition = new ExtensionObject(new StructureDefinition
            {
                BaseDataType = DataTypeIds.Structure,
                StructureType = StructureType.Structure,
                Fields = fields.ToArray()
            });
        }
    }

    /// <summary>模型处理保留其实际执行成本，并通过网络逐字节核对完整编码。</summary>
    private async ValueTask ModelWorkloadAsync(int iteration, CancellationToken cancellationToken)
    {
        if (_workload == "ModelStaticModels")
        {
            await StaticModelWorkloadAsync(iteration, cancellationToken);
            return;
        }
        if (_workload == "ModelNodeSet2") _ = ImportModel(_modelSystemContext!);
        else if (_workload == "ModelDictionary103")
        {
            if (ModelContract.Cold) await DiscoverModelAsync(cancellationToken);
        }
        else if (_workload is "ModelCacheInvalidation" or "ModelDataTypeDefinition" or "ModelExportModel")
        {
            if (_workload == "ModelCacheInvalidation" || ModelContract.Cold)
            {
                _modelTypes = Array.Empty<Structure>();
                _modelNodes = ImportModel(_modelSystemContext!);
                _modelContext = CreateModelContext(_modelContext!);
                _modelSystemContext!.EncodeableFactory = _modelContext.Factory;
            }
            if (ModelContract.Cold || _workload == "ModelCacheInvalidation") await DiscoverModelAsync(cancellationToken);
            if (_workload == "ModelExportModel")
            {
                var exported = new UANodeSet();
                foreach (var node in _modelNodes!) exported.Export(_modelSystemContext!, node);
                using var stream = new MemoryStream();
                exported.Write(stream);
                stream.Position = 0;
                var nodes = new NodeStateCollection();
                UANodeSet.Read(stream)!.Import(_modelSystemContext!, nodes);
                if (nodes.OfType<DataTypeState>().Count() != ModelContract.TypeCount) throw new InvalidOperationException("The exported model cannot be imported.");
            }
        }
        var value = CreateModelValue(iteration);
        var bytes = EncodeModelValue(value);
        var writeResponse = await _discovery!.TransportChannel.SendRequestAsync(new WriteRequest
        {
            RequestHeader = Header(),
            NodesToWrite = new[] { new WriteValue { NodeId = _modelVariable,
                AttributeId = Attributes.Value, Value = new DataValue(value) } }
        }, cancellationToken);
        // 先保留服务错误码，不能让响应强转覆盖字典值解码失败的真实原因。
        Good(writeResponse.ResponseHeader.ServiceResult);
        var response = (WriteResponse)writeResponse;
        Good(response.ResponseHeader.ServiceResult);
        if (response.Results.Count != 1) throw new InvalidOperationException("The model write result is incomplete.");
        Good(response.Results[0]);
        await InjectFaultAsync(cancellationToken);
        var read = (ReadResponse)await _discovery.TransportChannel.SendRequestAsync(new ReadRequest
        {
            RequestHeader = Header(),
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { new ReadValueId { NodeId = _modelVariable, AttributeId = Attributes.Value } }
        }, cancellationToken);
        Good(read.ResponseHeader.ServiceResult);
        if (read.Results.Count != 1) throw new InvalidOperationException("The model read result is incomplete.");
        Good(read.Results[0].StatusCode);
        if (!bytes.AsSpan().SequenceEqual(EncodeModelValue(read.Results[0].WrappedValue)))
            throw new InvalidOperationException("The model value changed across the network.");
    }

    /// <summary>官方生成类型完成完整编解码与 TCP 往返，冷模式逐次重建工厂，热模式复用注册。</summary>
    private async ValueTask StaticModelWorkloadAsync(int iteration, CancellationToken cancellationToken)
    {
        if (ModelContract.Cold)
        {
            _modelContext = CreateModelContext(_modelContext!);
            StaticModelCatalog.Register(_modelContext.Factory, _modelVariable.NamespaceIndex);
        }
        try
        {
            var enumeration = iteration % ModelContract.TypeCount == 3;
            var expected = enumeration ? null : StaticModelCatalog.Value(iteration, _modelVariable.NamespaceIndex);
            var value = enumeration ? Variant.From(StaticModelCatalog.StateValue(iteration)) : Variant.From(new ExtensionObject(expected!));
            var bytes = EncodeModelValue(value);
            var write = (WriteResponse)await _discovery!.TransportChannel.SendRequestAsync(new WriteRequest
            {
                RequestHeader = Header(),
                NodesToWrite = new[] { new WriteValue
                { NodeId = _modelVariable, AttributeId = Attributes.Value, Value = new DataValue(value) } }
            }, cancellationToken);
            Good(write.ResponseHeader.ServiceResult);
            RequireStatuses(write.Results, 1);
            await InjectFaultAsync(cancellationToken);
            var read = (ReadResponse)await _discovery.TransportChannel.SendRequestAsync(new ReadRequest
            {
                RequestHeader = Header(),
                TimestampsToReturn = TimestampsToReturn.Neither,
                NodesToRead = new[] { new ReadValueId { NodeId = _modelVariable, AttributeId = Attributes.Value } }
            }, cancellationToken);
            Good(read.ResponseHeader.ServiceResult);
            if (read.Results.Count != 1) throw new InvalidOperationException("The generated model read response is incomplete.");
            Good(read.Results[0].StatusCode);
            var actualValue = read.Results[0].WrappedValue;
            if (enumeration
                ? actualValue.TypeInfo.BuiltInType != BuiltInType.Int32 || actualValue.GetInt32() != StaticModelCatalog.StateValue(iteration)
                : !actualValue.GetExtensionObject().TryGetValue(out StaticModelRecord? actual, _modelContext) || !expected!.ContentEquals(actual))
                throw new InvalidOperationException("The generated model value changed across the network.");
            if (!bytes.AsSpan().SequenceEqual(EncodeModelValue(actualValue)))
                throw new InvalidOperationException("The generated model value changed across the network.");
        }
        finally
        {
            if (ModelContract.Cold) _modelContext = CreateModelContext(_modelContext!);
        }
    }

    /// <summary>每个业务值与候选保持一致，结构、矩阵及未知正文均由官方类型表达。</summary>
    private Variant CreateModelValue(int iteration)
    {
        if (_workload == "ModelBinaryPrimitives") return Variant.From((ArrayOf<Variant>)new[]
        {
            Variant.From((iteration & 1) == 0), Variant.From(long.MinValue + iteration), Variant.From(ulong.MaxValue - (uint)iteration),
            Variant.From(iteration + .125), Variant.From(ModelContract.Label), Variant.From(DateTime.UnixEpoch.AddTicks(iteration)),
            Variant.From(ByteString.Create(TransportContract.EventId(iteration, 1)))
        });
        if (_workload == "ModelNodeId") return Variant.From((ArrayOf<NodeId>)new[] { new NodeId((uint)iteration + 1),
            new NodeId("节点😀." + iteration, _modelVariable.NamespaceIndex), new NodeId(new Guid(TransportContract.EventId(iteration, 2)), _modelVariable.NamespaceIndex),
            new NodeId(ByteString.Create(TransportContract.EventId(iteration, 3)), _modelVariable.NamespaceIndex) });
        if (_workload == "ModelMatrix") return Variant.From(ModelContract.Samples(iteration).ToMatrixOf(2, 2));
        if (_workload == "ModelEnumeration")
        {
            if (!_modelEnumeration!.TryGetValue("Running", out var value) || value != 4
                || !_modelEnumeration.TryGetSymbol(9, out var symbol) || symbol != "Faulted")
                throw new InvalidOperationException("The enumeration metadata is incorrect.");
            return Variant.From((iteration % 4) switch { 0 => 0, 1 => 4, 2 => 9, _ => 12345 });
        }
        if (_workload == "ModelUnknownExtension") return Variant.From(new ExtensionObject(new ExpandedNodeId(9999u, _modelVariable.NamespaceIndex),
            ByteString.Create(TransportContract.EventId(iteration, 4))));
        var typeIndex = _workload == "ModelOptionalStructure" ? 1 : 0;
        if (ModelContract.TypeCount > 5 && _workload is "ModelRuntimeValues" or "ModelDataTypeDefinition" or "ModelDictionary103" or "ModelCacheInvalidation")
        {
            var slot = iteration % (ModelContract.TypeCount - 4);
            typeIndex = slot == 0 ? 0 : slot + 2;
        }
        var record = (Structure)_modelTypes[typeIndex].CreateInstance();
        record[0] = Variant.From(iteration);
        if (_workload != "ModelOptionalStructure" || (iteration & 1) == 0) record[1] = Variant.From(ModelContract.Label);
        if (_workload != "ModelOptionalStructure" || iteration % 3 == 0) record[2] = Variant.From((ArrayOf<double>)ModelContract.Samples(iteration));
        if (_workload == "ModelUnion")
        {
            var selector = (uint)(iteration % 4);
            record = (Structure)_modelUnions[selector].CreateInstance();
            if (selector == 1) record[0] = Variant.From(iteration);
            else if (selector == 2) record[1] = Variant.From(ModelContract.Label);
            else if (selector == 3) record[2] = Variant.From((ArrayOf<double>)ModelContract.Samples(iteration));
        }
        if (_workload == "ModelNested")
        {
            var next = (Structure)_modelTypes[0].CreateInstance();
            next[0] = Variant.From(iteration + 1);
            next[1] = Variant.From(ModelContract.Label);
            next[2] = Variant.From((ArrayOf<double>)ModelContract.Samples(iteration + 1));
            var container = (Structure)_modelTypes[2].CreateInstance();
            container[0] = Variant.FromStructure(record);
            container[1] = Variant.FromStructure((ArrayOf<Structure>)new[] { record, next });
            record = container;
        }
        if (_workload == "ModelQuota") VerifyModelQuota(record, iteration);
        if (_workload == "ModelSubtypedFields")
        {
            var container = (Structure)_modelTypes[2].CreateInstance();
            container[0] = Variant.From(new ExtensionObject(record));
            record = container;
        }
        if (_workload == "ModelOptionSet")
        {
            record = (Structure)_modelTypes[^1].CreateInstance();
            record[0] = Variant.From(ByteString.Create(new byte[] { (byte)(iteration & 0x89) }));
            record[1] = Variant.From(ByteString.Create(new byte[] { 0x89 }));
        }
        if (_workload == "ModelXmlJson")
        {
            using var xmlStream = new MemoryStream();
            using (var writer = XmlWriter.Create(xmlStream, new XmlWriterSettings { Encoding = new UTF8Encoding(false), CloseOutput = false }))
            using (var xml = new XmlEncoder(record.XmlName, writer, _modelContext!)) { record.Encode(xml); xml.Close(); }
            xmlStream.Position = 0;
            using var xmlReader = XmlReader.Create(xmlStream);
            using var xmlDecoder = new XmlDecoder(null, xmlReader, _modelContext!);
            var xmlValue = (Structure)record.CreateInstance();
            xmlValue.Decode(xmlDecoder);
            xmlDecoder.Close(true);
            using var jsonStream = new MemoryStream();
            using (var json = new JsonEncoder(jsonStream, _modelContext!, JsonEncoderOptions.Compact)) { json.WriteExtensionObject("Value", new ExtensionObject(record)); json.Close(); }
            jsonStream.Position = 0;
            using var jsonDecoder = new JsonDecoder(jsonStream, _modelContext!);
            var extension = jsonDecoder.ReadExtensionObject("Value");
            if (!record.IsEqual(xmlValue))
                throw new InvalidOperationException("The runtime model XML round trip failed.");
            if (!extension.TryGetValue(out IEncodeable? jsonValue, _modelContext) || !record.IsEqual(jsonValue))
                throw new InvalidOperationException("The runtime model JSON round trip failed.");
        }
        return Variant.From(new ExtensionObject(record));
    }

    /// <summary>官方原生上下文施加相同数组配额，要求越界编码和解码失败及边界正文完整恢复。</summary>
    private void VerifyModelQuota(Structure record, int iteration)
    {
        var limited = new ServiceMessageContext(_modelContext!, new ReferenceTelemetry()) { MaxArrayLength = 3 };
        byte[] bytes;
        using (var encoder = new BinaryEncoder(_modelContext!))
        {
            record.Encode(encoder);
            bytes = encoder.CloseAndReturnBuffer()!;
        }
        var rejected = false;
        try
        {
            using var encoder = new BinaryEncoder(limited);
            record.Encode(encoder);
            encoder.CloseAndReturnBuffer();
        }
        catch (ServiceResultException error) when (error.StatusCode == StatusCodes.BadEncodingLimitsExceeded) { rejected = true; }
        if (!rejected) throw new InvalidOperationException("The model encoder accepted an array above its quota.");
        rejected = false;
        try
        {
            using var decoder = new BinaryDecoder(bytes, limited);
            ((Structure)_modelTypes[0].CreateInstance()).Decode(decoder);
        }
        catch (ServiceResultException error) when (error.StatusCode == StatusCodes.BadEncodingLimitsExceeded) { rejected = true; }
        if (!rejected) throw new InvalidOperationException("The model decoder accepted an array above its quota.");
        record[2] = Variant.From((ArrayOf<double>)ModelContract.Samples(iteration)[..3]);
        using var boundaryEncoder = new BinaryEncoder(limited);
        record.Encode(boundaryEncoder);
        var boundary = boundaryEncoder.CloseAndReturnBuffer()!;
        using var boundaryDecoder = new BinaryDecoder(boundary, limited);
        var decoded = (Structure)_modelTypes[0].CreateInstance();
        decoded.Decode(boundaryDecoder);
        if (boundaryDecoder.Position != boundary.Length || !record.IsEqual(decoded))
            throw new InvalidOperationException("The model quota boundary did not round trip.");
    }

    /// <summary>通过官方编码器往返一次并检查完整消费，远端返回值按相同线格式比较。</summary>
    private byte[] EncodeModelValue(Variant value)
    {
        using var encoder = new BinaryEncoder(_modelContext!);
        encoder.WriteVariant(null, value);
        var bytes = encoder.CloseAndReturnBuffer()!;
        using var decoder = new BinaryDecoder(bytes, _modelContext!);
        var decoded = decoder.ReadVariant(null);
        if (decoder.Position != bytes.Length) throw new InvalidOperationException("The binary model value was not fully consumed.");
        using var verification = new BinaryEncoder(_modelContext!);
        verification.WriteVariant(null, decoded);
        if (!bytes.AsSpan().SequenceEqual(verification.CloseAndReturnBuffer()))
            throw new InvalidOperationException("The model binary value did not round trip.");
        return bytes;
    }

    /// <summary>重建私有模型工厂，同时保持线上命名空间、服务端表和全部编码配额。</summary>
    private static ServiceMessageContext CreateModelContext(IServiceMessageContext source) => new(new ReferenceTelemetry(), EncodeableFactory.Create())
    {
        NamespaceUris = new NamespaceTable(source.NamespaceUris),
        ServerUris = new StringTable(source.ServerUris),
        MaxStringLength = source.MaxStringLength,
        MaxByteStringLength = source.MaxByteStringLength,
        MaxArrayLength = source.MaxArrayLength,
        MaxMessageSize = source.MaxMessageSize,
        MaxEncodingNestingLevels = source.MaxEncodingNestingLevels,
        MaxDecoderRecoveries = source.MaxDecoderRecoveries
    };
}
