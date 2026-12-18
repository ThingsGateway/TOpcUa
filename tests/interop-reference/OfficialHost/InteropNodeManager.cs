using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;

using OfficialOptional = Opc.Ua.Encoders.StructureWithOptionalFields;
using OfficialStructure = Opc.Ua.Encoders.Structure;
using OfficialUnion = Opc.Ua.Encoders.Union;

namespace TOpcUa.InteropReference;

/// <summary>
/// 提供可写标量、只读极值、范围数组与方法，供新客户端独立检查线上值和逐项失败。
/// </summary>
internal sealed class InteropNodeManager : AsyncCustomNodeManager
{
    /// <summary>
    /// PacketType 的第一个可选字段是 Note，其存在位独立于字段正文是否为 null。
    /// </summary>
    private const uint NotePresentMask = 1u << 0;

    /// <summary>
    /// PacketType 的第二个可选字段是 Numbers，空数组与 null 均可保留此位。
    /// </summary>
    private const uint NumbersPresentMask = 1u << 1;

    /// <summary>
    /// PacketType 的第三个可选字段是 Raw，省略时不得写入字段正文。
    /// </summary>
    private const uint RawPresentMask = 1u << 2;

    /// <summary>
    /// 官方解码后的完整值校验与计数串行提交，错误写入不推进预期阶段。
    /// </summary>
    private readonly object _complexWriteGate = new();

    /// <summary>
    /// 成功写入次数独立发布为只读变量，不从客户端回传计数。
    /// </summary>
    private BaseDataVariableState? _complexWriteCounter;

    /// <summary>
    /// 当前服务实例的复杂值写入阶段，随全新宿主重置。
    /// </summary>
    private uint _complexWrites;

    /// <summary>显式历史场景的provider只属于本管理器，在全部已接纳请求排空之后释放。</summary>
    private OfficialHistoryModel? _history;

    /// <summary>
    /// 由官方工厂传入当前配置，节点使用此管理器实际登记的命名空间。
    /// </summary>
    internal InteropNodeManager(IServerInternal server, ApplicationConfiguration configuration)
        : base(server, configuration, InteropNodeManagerFactory.ModelNamespace)
    {
    }

    /// <summary>仅在显式节点管理互通场景启用官方公开管理入口，其它验证保留官方默认关闭状态。</summary>
    public override bool AllowNodeManagement => Environment.GetEnvironmentVariable("OPCUA_INTEROP_NODE_MANAGEMENT_SERVICES") == "true";

    /// <summary>
    /// 安装确定性初始值和标准 Objects 引用，避免客户端依赖注册顺序或宿主内部对象。
    /// </summary>
    public override async ValueTask CreateAddressSpaceAsync(IDictionary<NodeId, IList<IReference>> externalReferences,
        CancellationToken cancellationToken = default)
    {
        var namespaceIndex = NamespaceIndexes[0];
        var nodes = new[]
        {
            Variable("Setpoint", DataTypeIds.Double, ValueRanks.Scalar, Variant.From(42.5), AccessLevels.CurrentReadOrWrite, namespaceIndex),
            Variable("ReadOnlyCounter", DataTypeIds.UInt64, ValueRanks.Scalar, Variant.From(ulong.MaxValue), AccessLevels.CurrentRead, namespaceIndex),
            Variable("Array", DataTypeIds.Int32, ValueRanks.OneDimension,
                Variant.From(new ArrayOf<int>(new[] { 10, 20, 30, 40 })), AccessLevels.CurrentReadOrWrite, namespaceIndex)
        };
        foreach (var node in nodes)
        {
            node.AddReference(ReferenceTypeIds.Organizes, true, ObjectIds.ObjectsFolder);
            await AddPredefinedNodeAsync(SystemContext, node, PredefinedNodeRegistration.TopLevel, cancellationToken);
        }

        await InstallMethodsAsync(namespaceIndex, cancellationToken);
        await InstallComplexTypesAsync(namespaceIndex, cancellationToken);
        if (Environment.GetEnvironmentVariable("OPCUA_INTEROP_HISTORY_SERVICES") == "true")
        {
            _history = new OfficialHistoryModel(namespaceIndex);
            await AddPredefinedNodeAsync(SystemContext, _history.Variable, PredefinedNodeRegistration.TopLevel, cancellationToken);
            await AddPredefinedNodeAsync(SystemContext, _history.Notifier, PredefinedNodeRegistration.TopLevel, cancellationToken);
            await AddPredefinedNodeAsync(SystemContext, _history.AggregateVariable, PredefinedNodeRegistration.TopLevel, cancellationToken);
        }
        if (Environment.GetEnvironmentVariable("OPCUA_INTEROP_EVENT_SERVICES") == "true")
        {
            var source = OfficialEventModel.Create(namespaceIndex);
            await AddPredefinedNodeAsync(SystemContext, source, PredefinedNodeRegistration.TopLevel, cancellationToken);
            await AddRootNotifierAsync(source, cancellationToken);
        }
        await AddReverseReferencesAsync(externalReferences, cancellationToken);
    }

    /// <summary>只将显式安装的三个节点路由到官方归档，未知节点和普通变量继续遵循官方默认合同。</summary>
    protected override IHistorianProvider? GetHistorianProvider(NodeState node)
        => _history != null && (node == _history.Variable || node == _history.Notifier || node == _history.AggregateVariable)
            ? _history.Provider : base.GetHistorianProvider(node);

    /// <summary>基类完成请求排空后才销毁归档，异步关闭和同步关闭共享相同完成边界。</summary>
    protected override async ValueTask DisposeAsyncCore()
    {
        try { await base.DisposeAsyncCore().ConfigureAwait(false); }
        finally { _history?.Dispose(); _history = null; }
    }

    /// <summary>
    /// 通过官方公开容器发布三种类型，定义和默认编码只在服务器运行时存在。
    /// </summary>
    private async ValueTask InstallComplexTypesAsync(ushort namespaceIndex, CancellationToken cancellationToken)
    {
        var readingDefinition = Definition("ReadingType", StructureType.Structure, namespaceIndex, new[]
        {
            Field("Code", DataTypeIds.Int32),
            Field("Text", DataTypeIds.String),
            Field("Samples", DataTypeIds.Double, ValueRanks.OneDimension)
        });
        var reading = new OfficialStructure(new XmlQualifiedName("ReadingType", InteropNodeManagerFactory.ModelNamespace),
            Expanded("ReadingType", namespaceIndex), Expanded("ReadingType.Binary", namespaceIndex), default, readingDefinition,
            new Dictionary<string, BuiltInType> { ["Code"] = BuiltInType.Int32, ["Text"] = BuiltInType.String, ["Samples"] = BuiltInType.Double });
        var selectionDefinition = Definition("SelectionType", StructureType.Union, namespaceIndex, new[]
        {
            Field("Integer", DataTypeIds.Int64),
            Field("Text", DataTypeIds.String),
            Field("Record", new NodeId("ReadingType", namespaceIndex))
        });
        var selection = new OfficialUnion(new XmlQualifiedName("SelectionType", InteropNodeManagerFactory.ModelNamespace),
            Expanded("SelectionType", namespaceIndex), Expanded("SelectionType.Binary", namespaceIndex), default, selectionDefinition,
            new Dictionary<string, BuiltInType> { ["Integer"] = BuiltInType.Int64, ["Text"] = BuiltInType.String, ["Record"] = BuiltInType.Null });
        var packetDefinition = Definition("PacketType", StructureType.StructureWithOptionalFields, namespaceIndex, new[]
        {
            Field("Sequence", DataTypeIds.UInt64),
            Field("Primary", new NodeId("ReadingType", namespaceIndex)),
            Field("Choice", new NodeId("SelectionType", namespaceIndex)),
            Field("Records", new NodeId("ReadingType", namespaceIndex), ValueRanks.OneDimension),
            Field("Opaque", DataTypeIds.Structure),
            Field("Note", DataTypeIds.String, optional: true),
            Field("Numbers", DataTypeIds.Int32, ValueRanks.OneDimension, optional: true),
            Field("Raw", DataTypeIds.ByteString, optional: true)
        });
        var packet = new OfficialOptional(new XmlQualifiedName("PacketType", InteropNodeManagerFactory.ModelNamespace),
            Expanded("PacketType", namespaceIndex), Expanded("PacketType.Binary", namespaceIndex), default, packetDefinition,
            new Dictionary<string, BuiltInType>
            {
                ["Sequence"] = BuiltInType.UInt64,
                ["Primary"] = BuiltInType.Null,
                ["Choice"] = BuiltInType.Null,
                ["Records"] = BuiltInType.Null,
                ["Opaque"] = BuiltInType.ExtensionObject,
                ["Note"] = BuiltInType.String,
                ["Numbers"] = BuiltInType.Int32,
                ["Raw"] = BuiltInType.ByteString
            });
        var builder = Server.Factory.Builder;
        builder.AddEncodeableType(reading).AddEncodeableType(selection).AddEncodeableType(packet).Commit();
        await InstallDataTypeAsync("ReadingType", readingDefinition, namespaceIndex, cancellationToken);
        await InstallDataTypeAsync("SelectionType", selectionDefinition, namespaceIndex, cancellationToken);
        await InstallDataTypeAsync("PacketType", packetDefinition, namespaceIndex, cancellationToken);

        packet["Sequence"] = Variant.From(ulong.MaxValue);
        packet["Primary"] = Variant.FromStructure(Reading(reading, int.MinValue, "初始", new[] { -1.25, 2.5 }));
        var initialChoice = (OfficialUnion)selection.CreateInstance();
        initialChoice["Integer"] = Variant.From(long.MinValue);
        packet["Choice"] = Variant.FromStructure(initialChoice);
        packet["Records"] = Variant.FromStructure(new ArrayOf<OfficialStructure>(new[]
        {
            Reading(reading, 1, null, null), Reading(reading, 2, string.Empty, Array.Empty<double>())
        }));
        packet["Opaque"] = Variant.From(new ExtensionObject(Expanded("Opaque.Binary", namespaceIndex),
            new ByteString(new byte[] { 0, 255, 16, 128, 1 })));
        packet["Numbers"] = Variant.From(ArrayOf<int>.Empty);
        var owner = new BaseObjectState(null)
        {
            NodeId = new NodeId("Complex", namespaceIndex),
            BrowseName = new QualifiedName("Complex", namespaceIndex),
            DisplayName = new LocalizedText("Complex"),
            TypeDefinitionId = ObjectTypeIds.BaseObjectType
        };
        var value = Variable("Complex.Packet", new NodeId("PacketType", namespaceIndex), ValueRanks.Scalar,
            Variant.FromStructure(packet), AccessLevels.CurrentReadOrWrite, namespaceIndex);
        value.ReferenceTypeId = ReferenceTypeIds.HasComponent;
        value.OnSimpleWriteValue = ValidateComplexWrite;
        owner.AddChild(value);
        _complexWriteCounter = Variable("Complex.WriteCount", DataTypeIds.UInt32, ValueRanks.Scalar,
            Variant.From(0u), AccessLevels.CurrentRead, namespaceIndex);
        _complexWriteCounter.ReferenceTypeId = ReferenceTypeIds.HasComponent;
        owner.AddChild(_complexWriteCounter);
        owner.AddReference(ReferenceTypeIds.Organizes, true, ObjectIds.ObjectsFolder);
        await AddPredefinedNodeAsync(SystemContext, owner, PredefinedNodeRegistration.TopLevel, cancellationToken);
    }

    /// <summary>
    /// 类型节点及标准 HasEncoding 引用与实际容器保持同一身份，允许远端按标准属性发现。
    /// </summary>
    private async ValueTask InstallDataTypeAsync(string name, StructureDefinition definition, ushort namespaceIndex,
        CancellationToken cancellationToken)
    {
        var node = new DataTypeState
        {
            NodeId = new NodeId(name, namespaceIndex),
            BrowseName = new QualifiedName(name, namespaceIndex),
            DisplayName = new LocalizedText(name),
            SuperTypeId = definition.BaseDataType,
            IsAbstract = false,
            DataTypeDefinition = new ExtensionObject(definition)
        };
        node.AddChild(new BaseObjectState(node)
        {
            NodeId = definition.DefaultEncodingId,
            BrowseName = new QualifiedName("Default Binary"),
            DisplayName = new LocalizedText("Default Binary"),
            ReferenceTypeId = ReferenceTypeIds.HasEncoding,
            TypeDefinitionId = ObjectTypeIds.DataTypeEncodingType
        });
        await AddPredefinedNodeAsync(SystemContext, node, PredefinedNodeRegistration.TopLevel, cancellationToken);
    }

    /// <summary>
    /// 结构定义是官方公开模型数据，子结构在线内联编码，Union 使用标准 Union 父类型。
    /// </summary>
    private static StructureDefinition Definition(string name, StructureType kind, ushort namespaceIndex, StructureField[] fields)
    {
        return new StructureDefinition
        {
            DefaultEncodingId = new NodeId(name + ".Binary", namespaceIndex),
            BaseDataType = kind == StructureType.Union ? DataTypeIds.Union : DataTypeIds.Structure,
            StructureType = kind,
            Fields = fields
        };
    }

    /// <summary>
    /// 字段显式声明固定秩和可选位，不依靠 CLR 类型反射推导线上定义。
    /// </summary>
    private static StructureField Field(string name, NodeId type, int rank = ValueRanks.Scalar, bool optional = false)
    {
        return new StructureField { Name = name, DataType = type, ValueRank = rank, IsOptional = optional };
    }

    /// <summary>
    /// 官方工厂以命名空间 URI 索引类型，序列化时再映射回当前会话的数值索引。
    /// </summary>
    private ExpandedNodeId Expanded(string name, ushort namespaceIndex)
    {
        return NodeId.ToExpandedNodeId(new NodeId(name, namespaceIndex), Server.NamespaceUris);
    }

    /// <summary>
    /// 初始嵌套值通过官方固定容器构造，必填 null 与空值分别编码。
    /// </summary>
    private static OfficialStructure Reading(OfficialStructure type, int code, string? text, double[]? samples)
    {
        var value = (OfficialStructure)type.CreateInstance();
        value["Code"] = Variant.From(code);
        value["Text"] = text == null ? default : Variant.From(text);
        value["Samples"] = Variant.From(samples == null ? ArrayOf<double>.Null : new ArrayOf<double>(samples));
        return value;
    }

    /// <summary>
    /// 必须由官方解码器恢复完整类型并通过当前阶段校验才接受写入，拒绝原始二进制回显。
    /// </summary>
    private ServiceResult ValidateComplexWrite(ISystemContext context, NodeState node, ref Variant value)
    {
        lock (_complexWriteGate)
        {
            if (!value.TryGetStructure<OfficialOptional>(out OfficialOptional? packet)
                || packet.TypeId != Expanded("PacketType", NamespaceIndexes[0]) || _complexWrites >= 3)
            {
                return StatusCodes.BadTypeMismatch;
            }

            if (!MatchesComplexWrite(packet, _complexWrites + 1))
            {
                return StatusCodes.BadInvalidArgument;
            }

            _complexWrites++;
            _complexWriteCounter!.Value = Variant.From(_complexWrites);
            _complexWriteCounter.Timestamp = DateTimeUtc.Now;
            return ServiceResult.Good;
        }
    }

    /// <summary>
    /// 独立检查客户端写入的全部字段与实际可选掩码，选中 null 的 Union 仍须保留分支号。
    /// </summary>
    private bool MatchesComplexWrite(OfficialOptional packet, uint stage)
    {
        if (!packet["Primary"].TryGetStructure<OfficialStructure>(out OfficialStructure? primary)
            || !packet["Choice"].TryGetStructure<OfficialUnion>(out OfficialUnion? choice))
        {
            return false;
        }

        var opaque = packet["Opaque"].GetExtensionObject();
        if (opaque.TypeId != Expanded("Opaque.Binary", NamespaceIndexes[0]) || !opaque.TryGetAsBinary(out var body)
            || !body.Span.SequenceEqual(new byte[] { 0, 255, 16, 128, 1 }))
        {
            return false;
        }

        var records = packet["Records"].GetStructureArray<OfficialStructure>();
        switch (stage)
        {
            case 1:
                return packet["Sequence"].GetUInt64() == 0 && MatchesReading(primary, int.MaxValue, "written Δ", new[] { 0.25, -3.5 })
                    && choice.SwitchField == 2 && choice["Text"].GetString() == null && !records.IsNull && records.Count == 0
                    && packet.EncodingMask == (NotePresentMask | NumbersPresentMask | RawPresentMask)
                    && packet["Note"].GetString() == null && packet["Numbers"].GetInt32Array().IsNull
                    && packet["Raw"].GetByteString() == ByteString.Empty;
            case 2:
                return packet["Sequence"].GetUInt64() == ulong.MaxValue - 1 && MatchesReading(primary, 0, string.Empty, Array.Empty<double>())
                    && choice.SwitchField == 3 && choice["Record"].TryGetStructure<OfficialStructure>(out OfficialStructure? nested)
                    && MatchesReading(nested, 17, "nested", new[] { 17.5 }) && records.IsNull
                    && packet.EncodingMask == (NumbersPresentMask | RawPresentMask)
                    && packet["Numbers"].GetInt32Array().Span.SequenceEqual(new[] { int.MinValue, 0, int.MaxValue })
                    && packet["Raw"].GetByteString().IsNull;
            case 3:
                return packet["Sequence"].GetUInt64() == 42 && MatchesReading(primary, -1, null, null)
                    && choice.SwitchField == 0 && !records.IsNull && records.Count == 1
                    && MatchesReading(records[0], 7, "a", new[] { 7.0 }) && packet.EncodingMask == NotePresentMask
                    && packet["Note"].GetString() == string.Empty;
            default:
                return false;
        }
    }

    /// <summary>
    /// 官方结构访问器独立验证必填标量及数组的 null、空和有序元素，不重新使用新库解码。
    /// </summary>
    private static bool MatchesReading(OfficialStructure value, int code, string? text, double[]? samples)
    {
        var actual = value["Samples"].GetDoubleArray();
        return value.XmlName.Name == "ReadingType" && value["Code"].GetInt32() == code && value["Text"].GetString() == text
            && (samples == null ? actual.IsNull : !actual.IsNull && actual.Span.SequenceEqual(samples));
    }

    /// <summary>
    /// 安装带成功计数的独立对象；只有官方校验通过后的回调可以更新计数及三项输出。
    /// </summary>
    private async ValueTask InstallMethodsAsync(ushort namespaceIndex, CancellationToken cancellationToken)
    {
        var owner = new BaseObjectState(null)
        {
            NodeId = new NodeId("Calculator", namespaceIndex),
            BrowseName = new QualifiedName("Calculator", namespaceIndex),
            DisplayName = new LocalizedText("Calculator"),
            TypeDefinitionId = ObjectTypeIds.BaseObjectType
        };
        var counter = Variable("Calculator.CallCount", DataTypeIds.UInt32, ValueRanks.Scalar,
            Variant.From(0u), AccessLevels.CurrentRead, namespaceIndex);
        counter.ReferenceTypeId = ReferenceTypeIds.HasComponent;
        owner.AddChild(counter);
        var count = 0;
        foreach (var name in new[] { "Add", "Disabled" })
        {
            var method = new MethodState(owner)
            {
                NodeId = new NodeId("Calculator." + name, namespaceIndex),
                BrowseName = new QualifiedName(name, namespaceIndex),
                DisplayName = new LocalizedText(name),
                ReferenceTypeId = ReferenceTypeIds.HasComponent,
                Executable = name == "Add",
                UserExecutable = true
            };
            method.InputArguments = Arguments(method, BrowseNames.InputArguments, namespaceIndex, new[]
            {
                new Argument { Name = "Left", DataType = DataTypeIds.Int32, ValueRank = ValueRanks.Scalar },
                new Argument { Name = "Right", DataType = DataTypeIds.Int32, ValueRank = ValueRanks.Scalar },
                new Argument { Name = "Stamp", DataType = DataTypeIds.UInt64, ValueRank = ValueRanks.Scalar }
            });
            method.OutputArguments = Arguments(method, BrowseNames.OutputArguments, namespaceIndex, new[]
            {
                new Argument { Name = "Sum", DataType = DataTypeIds.Int64, ValueRank = ValueRanks.Scalar },
                new Argument { Name = "Stamp", DataType = DataTypeIds.UInt64, ValueRank = ValueRanks.Scalar },
                new Argument { Name = "CallCount", DataType = DataTypeIds.UInt32, ValueRank = ValueRanks.Scalar }
            });
            method.OnCallMethod2 = (_, _, _, inputs, outputs) =>
            {
                var current = checked((uint)Interlocked.Increment(ref count));
                outputs[0] = Variant.From((long)inputs[0].GetInt32() + inputs[1].GetInt32());
                outputs[1] = Variant.From(inputs[2].GetUInt64());
                outputs[2] = Variant.From(current);
                counter.Value = Variant.From(current);
                counter.Timestamp = DateTimeUtc.Now;
                return ServiceResult.Good;
            };
            owner.AddChild(method);
        }

        owner.AddReference(ReferenceTypeIds.Organizes, true, ObjectIds.ObjectsFolder);
        await AddPredefinedNodeAsync(SystemContext, owner, PredefinedNodeRegistration.TopLevel, cancellationToken);
    }

    /// <summary>
    /// 使用官方静态结构构造器发布 Argument 数组，标准属性名属于零命名空间且只读。
    /// </summary>
    private static PropertyState<ArrayOf<Argument>> Arguments(MethodState method, string name, ushort namespaceIndex,
        Argument[] values)
    {
        return new PropertyState<ArrayOf<Argument>>.Implementation<StructureBuilder<Argument>>(method)
        {
            NodeId = new NodeId(method.BrowseName.Name + "." + name, namespaceIndex),
            BrowseName = new QualifiedName(name),
            DisplayName = new LocalizedText(name),
            ReferenceTypeId = ReferenceTypeIds.HasProperty,
            TypeDefinitionId = VariableTypeIds.PropertyType,
            DataType = DataTypeIds.Argument,
            ValueRank = ValueRanks.OneDimension,
            AccessLevel = AccessLevels.CurrentRead,
            UserAccessLevel = AccessLevels.CurrentRead,
            Value = values,
            StatusCode = StatusCodes.Good,
            Timestamp = DateTimeUtc.Now
        };
    }

    /// <summary>
    /// 给每个业务变量明确指定类型、秩、访问权限及源时标，不借助上游示例或反射建模。
    /// </summary>
    private static BaseDataVariableState Variable(string name, NodeId dataType, int valueRank, Variant value,
        byte accessLevel, ushort namespaceIndex)
    {
        return new BaseDataVariableState(null)
        {
            NodeId = new NodeId(name, namespaceIndex),
            BrowseName = new QualifiedName(name, namespaceIndex),
            DisplayName = new LocalizedText(name),
            TypeDefinitionId = VariableTypeIds.BaseDataVariableType,
            DataType = dataType,
            ValueRank = valueRank,
            AccessLevel = accessLevel,
            UserAccessLevel = accessLevel,
            Value = value,
            StatusCode = StatusCodes.Good,
            Timestamp = DateTimeUtc.Now
        };
    }
}
