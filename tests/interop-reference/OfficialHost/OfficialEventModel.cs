using System;
using System.Security.Cryptography;

namespace TOpcUa.InteropReference;

/// <summary>官方宿主独立发布可订阅事件源和触发方法，使用官方BaseEventState产生真实事件。</summary>
internal static class OfficialEventModel
{
    /// <summary>返回给远端调用者的随机事件身份长度。</summary>
    private const int EventIdLength = 16;
    /// <summary>OPC UA标准严重度范围最小值。</summary>
    private const ushort MinimumSeverity = 1;
    /// <summary>OPC UA标准严重度范围最大值。</summary>
    private const ushort MaximumSeverity = 1000;

    /// <summary>由节点管理器登记整个独立子树并注册RootNotifier，不修改官方标准Server节点。</summary>
    internal static BaseObjectState Create(ushort namespaceIndex)
    {
        var source = new BaseObjectState(null)
        {
            NodeId = new NodeId("EventSource", namespaceIndex),
            BrowseName = new QualifiedName("EventSource", namespaceIndex),
            DisplayName = new LocalizedText("EventSource"),
            TypeDefinitionId = ObjectTypeIds.BaseObjectType,
            EventNotifier = EventNotifiers.SubscribeToEvents
        };
        source.AddReference(ReferenceTypeIds.Organizes, true, ObjectIds.ObjectsFolder);
        var method = new MethodState(source)
        {
            NodeId = new NodeId("RaiseEvent", namespaceIndex),
            BrowseName = new QualifiedName("RaiseEvent", namespaceIndex),
            DisplayName = new LocalizedText("RaiseEvent"),
            ReferenceTypeId = ReferenceTypeIds.HasComponent,
            Executable = true,
            UserExecutable = true
        };
        method.InputArguments = Arguments(method, BrowseNames.InputArguments, namespaceIndex,
            new Argument { Name = "Severity", DataType = DataTypeIds.UInt16, ValueRank = ValueRanks.Scalar });
        method.OutputArguments = Arguments(method, BrowseNames.OutputArguments, namespaceIndex,
            new Argument { Name = "EventId", DataType = DataTypeIds.ByteString, ValueRank = ValueRanks.Scalar });
        method.OnCallMethod2Async = async (context, _, _, inputs, outputs, cancellationToken) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var severity = inputs[0].GetUInt16();
            if (severity is < MinimumSeverity or > MaximumSeverity) return StatusCodes.BadInvalidArgument;
            var id = ByteString.Create(RandomNumberGenerator.GetBytes(EventIdLength));
            var value = new BaseEventState(source);
            value.Initialize(context, source, EventSeverity.Medium, new LocalizedText("Interop event"));
            if (value.EventId == null || value.Severity == null)
                throw new InvalidOperationException("The official event model did not initialize mandatory event fields.");
            value.EventId.Value = id;
            value.Severity.Value = severity;
            await source.ReportEventAsync(context, value, cancellationToken);
            outputs[0] = Variant.From(id);
            return ServiceResult.Good;
        };
        source.AddChild(method);
        return source;
    }

    /// <summary>独立标准Argument元数据使服务器按真实UInt16输入和ByteString输出校验方法合同。</summary>
    private static PropertyState<ArrayOf<Argument>> Arguments(MethodState method, string name, ushort namespaceIndex, Argument argument)
        => new PropertyState<ArrayOf<Argument>>.Implementation<StructureBuilder<Argument>>(method)
        {
            NodeId = new NodeId("RaiseEvent." + name, namespaceIndex),
            BrowseName = new QualifiedName(name),
            DisplayName = new LocalizedText(name),
            ReferenceTypeId = ReferenceTypeIds.HasProperty,
            TypeDefinitionId = VariableTypeIds.PropertyType,
            DataType = DataTypeIds.Argument,
            ValueRank = ValueRanks.OneDimension,
            AccessLevel = AccessLevels.CurrentRead,
            UserAccessLevel = AccessLevels.CurrentRead,
            StatusCode = StatusCodes.Good,
            Timestamp = DateTimeUtc.Now,
            Value = new[] { argument }
        };
}
