using System;
using System.Buffers;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.TransportBenchmarks;

/// <summary>通过候选原生类型目录和真实网络读写执行模型负载。</summary>
internal sealed partial class CandidateClient
{
    /// <summary>发现缓存属于当前客户端，失效负载显式重建同一远端类型。</summary>
    private UaComplexTypeLoader? _modelLoader;

    /// <summary>本地编解码和在线发现共用当前会话的原生注册表。</summary>
    private UaComplexTypeRegistry? _modelRegistry;

    /// <summary>静态描述覆盖本次全部类型，运行值轮换访问不同类型身份。</summary>
    private UaTypeDescriptor[] _modelDescriptors = Array.Empty<UaTypeDescriptor>();

    /// <summary>文本编码保留远端完整命名空间表。</summary>
    private UaTextEncodingContext? _modelTextContext;

    /// <summary>模型变量及类型使用远端实际分配的命名空间。</summary>
    private ushort _modelNamespace;

    /// <summary>模型正文写入服务端变量并回读，禁止只执行进程内计数器。</summary>
    private UaNodeId _modelVariable;

    /// <summary>在准备阶段绑定共享模型的真实远端身份。</summary>
    private async ValueTask PrepareModelsAsync(string[] namespaces, CancellationToken cancellationToken)
    {
        var index = Array.IndexOf(namespaces, ModelContract.NamespaceUri);
        if (index <= 0) throw new InvalidOperationException("The runtime model namespace is missing.");
        _modelNamespace = checked((ushort)index);
        _modelVariable = new UaNodeId(FanoutContract.OwnedName(ModelContract.RuntimeVariable, _clientIndex), _modelNamespace);
        if (_workload == "ModelStaticModels")
        {
            if (!ModelContract.Cold) _modelRegistry = StaticModelCatalog.Install(_modelNamespace);
            return;
        }
        _modelTextContext = new UaTextEncodingContext(namespaces);
        _modelRegistry = new UaComplexTypeRegistry();
        _modelDescriptors = CreateModelDescriptors(_modelNamespace, _workload);
        _modelRegistry.Register(_modelDescriptors);
        _modelLoader = new UaComplexTypeLoader(_client);
        if (_workload is "ModelDataTypeDefinition" or "ModelDictionary103" or "ModelExportModel" or "ModelRuntimeValues" or "ModelCacheInvalidation")
            await DiscoverModelAsync(cancellationToken);
    }

    /// <summary>全部远端类型进入原生发现图，旧字典通过服务器编码描述链在线加载。</summary>
    private async ValueTask DiscoverModelAsync(CancellationToken cancellationToken)
    {
        for (uint number = 1001; number <= 1000 + ModelContract.TypeCount; number++)
            await _modelLoader!.LoadAsync(new UaNodeId(number, _modelNamespace), cancellationToken);
        _modelRegistry = _modelLoader!.Registry;
        if (!_modelRegistry.TryGet(new UaNodeId(1001u, _modelNamespace), out var descriptor)
            || descriptor!.Fields.Count != 3 || descriptor.Fields[1].Name != "Label")
            throw new InvalidOperationException("The discovered model definition is incorrect.");
        for (var index = 0; index < _modelDescriptors.Length; index++)
        {
            if (!_modelRegistry.TryGet(new UaNodeId((uint)(1001 + index), _modelNamespace), out var current))
                throw new InvalidOperationException("A discovered model descriptor is missing.");
            _modelDescriptors[index] = current!;
        }
    }

    /// <summary>描述器只定义业务字段，实际编码计划由产品注册表建立。</summary>
    private static UaTypeDescriptor[] CreateModelDescriptors(ushort ns, string workload)
    {
        var fields = new[] { new UaFieldDescriptor("Number", UaNodeIds.Int32),
            new UaFieldDescriptor("Label", UaNodeIds.String), new UaFieldDescriptor("Samples", UaNodeIds.Double, IsArray: true) };
        var descriptors = new UaTypeDescriptor[ModelContract.TypeCount];
        var baseline = new[]
        {
            new UaTypeDescriptor(new UaNodeId(1001u, ns), new UaNodeId(2001u, ns), "Record", UaTypeKind.Structure,
                fields, namespaceUri: ModelContract.NamespaceUri, xmlEncodingId: new UaNodeId(3001u, ns)),
            new UaTypeDescriptor(new UaNodeId(1002u, ns), new UaNodeId(2002u, ns), "OptionalRecord", UaTypeKind.OptionalStructure,
                new[] { fields[0], fields[1] with { IsOptional = true }, fields[2] with { IsOptional = true } },
                namespaceUri: ModelContract.NamespaceUri, xmlEncodingId: new UaNodeId(3002u, ns)),
            new UaTypeDescriptor(new UaNodeId(1003u, ns), new UaNodeId(2003u, ns), "Container", UaTypeKind.Structure,
                new[] { new UaFieldDescriptor("Payload", UaNodeIds.Structure, AllowSubtypes: true) },
                namespaceUri: ModelContract.NamespaceUri, xmlEncodingId: new UaNodeId(3003u, ns)),
            new UaTypeDescriptor(new UaNodeId(1004u, ns), default, "State", UaTypeKind.Enumeration,
                enumMembers: new[] { new UaEnumMember("Stopped", 0), new UaEnumMember("Running", 4), new UaEnumMember("Faulted", 9) },
                namespaceUri: ModelContract.NamespaceUri),
            new UaTypeDescriptor(new UaNodeId(1005u, ns), new UaNodeId(2005u, ns), "Flags", UaTypeKind.OptionSet,
                new[] { new UaFieldDescriptor("Value", UaNodeIds.ByteString), new UaFieldDescriptor("ValidBits", UaNodeIds.ByteString) },
                enumMembers: new[] { new UaEnumMember("Read", 0), new UaEnumMember("Write", 3), new UaEnumMember("Alarm", 7) },
                namespaceUri: ModelContract.NamespaceUri, xmlEncodingId: new UaNodeId(3005u, ns))
        };
        if (workload is "ModelUnion" or "ModelNested")
            baseline[2] = new UaTypeDescriptor(new UaNodeId(1003u, ns), new UaNodeId(2003u, ns), "Container",
                workload == "ModelUnion" ? UaTypeKind.Union : UaTypeKind.Structure,
                workload == "ModelUnion" ? fields : new[]
                {
                    new UaFieldDescriptor("Payload", new UaNodeId(1001u, ns)),
                    new UaFieldDescriptor("Items", new UaNodeId(1001u, ns), IsArray: true)
                }, namespaceUri: ModelContract.NamespaceUri, xmlEncodingId: new UaNodeId(3003u, ns));
        baseline.CopyTo(descriptors, 0);
        for (var index = 6; index <= descriptors.Length; index++)
            descriptors[index - 1] = new UaTypeDescriptor(new UaNodeId((uint)(1000 + index), ns),
                new UaNodeId((uint)(2000 + index), ns), ModelContract.TypeName(index), UaTypeKind.Structure,
                fields, namespaceUri: ModelContract.NamespaceUri, xmlEncodingId: new UaNodeId((uint)(3000 + index), ns));
        return descriptors;
    }

    /// <summary>每次操作执行所选模型语义，再通过真实服务验证完整线值。</summary>
    private async ValueTask ModelWorkloadAsync(int iteration, CancellationToken cancellationToken)
    {
        if (_workload == "ModelStaticModels")
        {
            await StaticModelWorkloadAsync(iteration, cancellationToken);
            return;
        }
        if (_workload == "ModelNodeSet2")
        {
            var space = new UaAddressSpace(TransportContract.ServerUri);
            var imported = UaNodeSet.Parse(ModelContract.NodeSetFor(_workload), cancellationToken: cancellationToken);
            space.InstallNodeSets(new[] { imported }, cancellationToken);
            var ns = space.RegisterNamespace(ModelContract.NamespaceUri);
            for (var index = 1; index <= ModelContract.TypeCount; index++)
                if (!space.TryGetNode(new UaNodeId((uint)(1000 + index), ns), out _))
                    throw new InvalidOperationException("An imported model type is missing.");
        }
        else if (_workload == "ModelDictionary103")
        {
            if (ModelContract.Cold) _modelLoader!.Invalidate();
            await DiscoverModelAsync(cancellationToken);
        }
        else if (_workload is "ModelDataTypeDefinition" or "ModelCacheInvalidation" or "ModelExportModel")
        {
            if (ModelContract.Cold || _workload == "ModelCacheInvalidation") _modelLoader!.Invalidate();
            await DiscoverModelAsync(cancellationToken);
            if (_workload == "ModelExportModel")
            {
                var exported = _modelLoader!.ExportNodeSet(cancellationToken: cancellationToken);
                var space = new UaAddressSpace(TransportContract.ServerUri);
                space.InstallNodeSets(new[] { UaNodeSet.Parse(exported, cancellationToken: cancellationToken) }, cancellationToken);
                if (space.GetNodeSetModels().Count == 0) throw new InvalidOperationException("The exported model cannot be imported.");
            }
        }
        var value = CreateModelValue(iteration);
        var bytes = EncodeModelValue(value);
        var response = await _client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[] { new WriteValue
        {
            NodeId = _modelVariable, AttributeId = UaAttributeIds.Value, Value = new UaDataValue(value)
        } }
        }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        if (response.Results is not { Length: 1 }) throw new InvalidOperationException("The model write result is incomplete.");
        Good(response.Results[0]);
        await InjectFaultAsync(cancellationToken);
        var read = await _client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { new ReadValueId { NodeId = _modelVariable, AttributeId = UaAttributeIds.Value } }
        }, cancellationToken);
        Good(read.ResponseHeader.ServiceResult);
        if (read.Results is not { Length: 1 } || read.Results[0].Value is not { } actual)
            throw new InvalidOperationException("The model read result is incomplete.");
        Good(read.Results[0].StatusCode);
        if (!bytes.AsSpan().SequenceEqual(EncodeModelValue(actual))) throw new InvalidOperationException("The model value changed across the network.");
    }

    /// <summary>生成 CLR 类型完成二进制及 TCP 往返；冷模式每次安装并释放，热模式复用已安装模型。</summary>
    private async ValueTask StaticModelWorkloadAsync(int iteration, CancellationToken cancellationToken)
    {
        var registry = _modelRegistry ??= StaticModelCatalog.Install(_modelNamespace);
        try
        {
            if (registry.GetDescriptors().Count != ModelContract.TypeCount)
                throw new InvalidOperationException("The static model type count is incorrect.");
            var enumeration = iteration % ModelContract.TypeCount == 3;
            var expected = enumeration ? null : StaticModelCatalog.Value(iteration, _modelNamespace);
            var value = enumeration ? UaVariant.FromInt32(StaticModelCatalog.StateValue(iteration))
                : new UaVariant(UaBuiltInType.ExtensionObject, expected!.Encode());
            StaticModelRecord? decoded = null;
            if (expected != null)
            {
                decoded = StaticModelCatalog.Create(checked((int)expected.TypeNumber - 1000), _modelNamespace);
                decoded.Decode((UaExtensionObject)value.Value!);
                if (!expected.ContentEquals(decoded)) throw new InvalidOperationException("The generated model binary round trip failed.");
            }
            var write = await _client.WriteAsync(new WriteRequest
            {
                NodesToWrite = new[] { new WriteValue
            { NodeId = _modelVariable, AttributeId = UaAttributeIds.Value, Value = new UaDataValue(value) } }
            }, cancellationToken);
            Good(write.ResponseHeader.ServiceResult);
            RequireStatuses(write.Results, 1);
            await InjectFaultAsync(cancellationToken);
            var read = await _client.ReadAsync(new ReadRequest
            {
                TimestampsToReturn = TimestampsToReturn.Neither,
                NodesToRead = new[] { new ReadValueId { NodeId = _modelVariable, AttributeId = UaAttributeIds.Value } }
            }, cancellationToken);
            Good(read.ResponseHeader.ServiceResult);
            if (read.Results is not { Length: 1 } || read.Results[0].Value is not { IsArray: false } actual)
                throw new InvalidOperationException("The generated model read response is incomplete.");
            Good(read.Results[0].StatusCode);
            if (enumeration)
            {
                if (actual.Type != UaBuiltInType.Int32 || actual.GetInt32() != StaticModelCatalog.StateValue(iteration))
                    throw new InvalidOperationException("The generated enumeration value changed across the network.");
            }
            else
            {
                if (actual.Type != UaBuiltInType.ExtensionObject) throw new InvalidOperationException("The generated model type changed across the network.");
                decoded!.Decode((UaExtensionObject)actual.Value!);
                if (!expected!.ContentEquals(decoded)) throw new InvalidOperationException("The generated model value changed across the network.");
            }
        }
        finally
        {
            if (ModelContract.Cold)
            {
                registry.RemoveModels(new[] { ModelContract.NamespaceUri });
                _modelRegistry = null;
                if (registry.GetDescriptors().Count != 0) throw new InvalidOperationException("The static model remained registered.");
            }
        }
    }

    /// <summary>业务值包含随迭代变化的标量、数组、矩阵及实际扩展身份。</summary>
    private UaVariant CreateModelValue(int iteration)
    {
        if (_workload == "ModelBinaryPrimitives")
            return new UaVariant(UaBuiltInType.Variant, new[] { UaVariant.FromBoolean((iteration & 1) == 0),
                UaVariant.FromInt64(long.MinValue + iteration), UaVariant.FromUInt64(ulong.MaxValue - (uint)iteration),
                UaVariant.FromDouble(iteration + .125), new UaVariant(UaBuiltInType.String, ModelContract.Label),
                UaVariant.FromDateTime(DateTime.UnixEpoch.AddTicks(iteration)), new UaVariant(UaBuiltInType.ByteString, TransportContract.EventId(iteration, 1)) }, true);
        if (_workload == "ModelNodeId")
            return new UaVariant(UaBuiltInType.NodeId, new[] { new UaNodeId((uint)iteration + 1),
                new UaNodeId("节点😀." + iteration, _modelNamespace), new UaNodeId(new Guid(TransportContract.EventId(iteration, 2)), _modelNamespace),
                new UaNodeId(TransportContract.EventId(iteration, 3), _modelNamespace) }, true);
        if (_workload == "ModelMatrix") return new UaVariant(UaBuiltInType.Double, ModelContract.Samples(iteration), true, new[] { 2, 2 });
        if (_workload == "ModelEnumeration") return UaVariant.FromInt32((iteration % 4) switch { 0 => 0, 1 => 4, 2 => 9, _ => 12345 });
        if (_workload == "ModelUnknownExtension")
            return new UaVariant(UaBuiltInType.ExtensionObject, new UaExtensionObject(new UaNodeId(9999u, _modelNamespace), 1, TransportContract.EventId(iteration, 4)));
        var types = _modelDescriptors;
        var typeIndex = _workload == "ModelOptionalStructure" ? 1 : 0;
        if (ModelContract.TypeCount > 5 && _workload is "ModelRuntimeValues" or "ModelDataTypeDefinition" or "ModelDictionary103" or "ModelCacheInvalidation")
        {
            var slot = iteration % (ModelContract.TypeCount - 4);
            typeIndex = slot == 0 ? 0 : slot + 4;
        }
        var record = new UaStructureValue(types[typeIndex]) { [0] = iteration };
        if (_workload != "ModelOptionalStructure" || (iteration & 1) == 0) record[1] = ModelContract.Label;
        if (_workload != "ModelOptionalStructure" || iteration % 3 == 0) record[2] = ModelContract.Samples(iteration);
        if (_workload == "ModelUnion")
        {
            record = new UaStructureValue(types[2]);
            var selector = iteration % 4;
            if (selector == 1) record[0] = iteration;
            else if (selector == 2) record[1] = ModelContract.Label;
            else if (selector == 3) record[2] = ModelContract.Samples(iteration);
        }
        if (_workload == "ModelNested")
        {
            var next = new UaStructureValue(types[0]) { [0] = iteration + 1, [1] = ModelContract.Label, [2] = ModelContract.Samples(iteration + 1) };
            record = new UaStructureValue(types[2]) { [0] = record, [1] = new[] { record, next } };
        }
        if (_workload == "ModelQuota") VerifyModelQuota(record);
        if (_workload == "ModelSubtypedFields") record = new UaStructureValue(types[2]) { [0] = _modelRegistry!.Encode(record) };
        if (_workload == "ModelOptionSet") record = new UaStructureValue(types[4]) { [0] = new byte[] { (byte)(iteration & 0x89) }, [1] = new byte[] { 0x89 } };
        var extension = _modelRegistry!.Encode(record);
        var decoded = _modelRegistry.Decode(extension);
        if (!_modelRegistry.ContentEquals(record, decoded)) throw new InvalidOperationException("The runtime model binary round trip failed.");
        if (_workload == "ModelXmlJson")
        {
            var xml = _modelRegistry.EncodeXml(record, _modelTextContext!);
            var json = _modelRegistry.EncodeJson(record, _modelTextContext!);
            if (!_modelRegistry.ContentEquals(record, _modelRegistry.DecodeXml(record.Descriptor.DataTypeId, xml, _modelTextContext!))
                || !_modelRegistry.ContentEquals(record, _modelRegistry.DecodeJson(record.Descriptor.DataTypeId, json, _modelTextContext!)))
                throw new InvalidOperationException("The runtime model text round trip failed.");
        }
        return new UaVariant(UaBuiltInType.ExtensionObject, extension);
    }

    /// <summary>用真实数组配额分别验证越界编码和解码拒绝，边界合法正文继续完成网络往返。</summary>
    private void VerifyModelQuota(UaStructureValue record)
    {
        var limits = new UaEncodingLimits(maxArrayLength: 3);
        var encoded = _modelRegistry!.Encode(record);
        var rejected = false;
        try { _modelRegistry.Encode(record, limits); }
        catch (UaException error) when (error.StatusCode == UaStatusCodes.BadEncodingLimitsExceeded) { rejected = true; }
        if (!rejected) throw new InvalidOperationException("The model encoder accepted an array above its quota.");
        rejected = false;
        try { _modelRegistry.Decode(encoded, limits); }
        catch (UaException error) when (error.StatusCode == UaStatusCodes.BadDecodingError) { rejected = true; }
        if (!rejected) throw new InvalidOperationException("The model decoder accepted an array above its quota.");
        record[2] = ((double[])record[2]!)[..3];
        var boundary = _modelRegistry.Encode(record, limits);
        if (!_modelRegistry.ContentEquals(record, _modelRegistry.Decode(boundary, limits)))
            throw new InvalidOperationException("The model quota boundary did not round trip.");
    }

    /// <summary>独立编码后解码并检查完整消费，网络结果再按相同原生线格式逐字节比较。</summary>
    private static byte[] EncodeModelValue(UaVariant value)
    {
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        writer.WriteVariant(value);
        var reader = new UaBinaryReader(output.WrittenSpan);
        var decoded = reader.ReadVariant();
        reader.EnsureEnd();
        var verification = new ArrayBufferWriter<byte>();
        var verifyWriter = new UaBinaryWriter(verification);
        verifyWriter.WriteVariant(decoded);
        if (!output.WrittenSpan.SequenceEqual(verification.WrittenSpan)) throw new InvalidOperationException("The model binary value did not round trip.");
        return output.WrittenSpan.ToArray();
    }
}
