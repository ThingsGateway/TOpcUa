using System;
using System.Collections.Generic;

using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>
/// 在监听前按实际配置原子安装标准历史能力与聚合目录，已有同身份节点一律拒绝而不覆盖。
/// </summary>
internal static class UaServerCapabilitiesModel
{
    /// <summary>
    /// provider可声明的函数数量有界，避免在启动时枚举无界目录或分配无界节点图。
    /// </summary>
    private const int MaximumAggregateFunctions = 1024;

    /// <summary>
    /// 所有声明先在局部列表准备，provider或节点验证失败时不发布部分能力；可选角色声明只引用已安装的角色类型。
    /// </summary>
    internal static UaHistoryCapabilities Install(UaAddressSpace space, UaSubscriptionOptions subscriptions,
        UaHistoryOptions history, IUaHistoryStore? store, int maximumSessions,
        int maximumServiceOperations = UaServerConnection.MaximumServiceOperations)
    {
        var capabilities = Capture(store);
        var nodes = new List<UaNode>();
        var references = new List<UaModelReference>();
        AddType(nodes, references, UaNodeIds.ServerCapabilitiesType, "ServerCapabilitiesType");
        AddType(nodes, references, UaNodeIds.HistoryServerCapabilitiesType, "HistoryServerCapabilitiesType");
        AddType(nodes, references, UaNodeIds.HistoricalDataConfigurationType, "HistoricalDataConfigurationType");
        AddType(nodes, references, UaNodeIds.AggregateConfigurationType, "AggregateConfigurationType");
        AddType(nodes, references, UaNodeIds.AggregateFunctionType, "AggregateFunctionType");
        AddObject(nodes, references, UaNodeIds.ServerCapabilities, "ServerCapabilities", UaNodeIds.ServerCapabilitiesType, UaNodeIds.Server);
        AddRuntimeProperties(nodes, references, subscriptions, maximumSessions, maximumServiceOperations);
        AddObject(nodes, references, UaNodeIds.ServerCapabilitiesAggregateFunctions, "AggregateFunctions", UaNodeIds.FolderType, UaNodeIds.ServerCapabilities);
        AddObject(nodes, references, UaNodeIds.HistoryServerCapabilities, "HistoryServerCapabilities", UaNodeIds.HistoryServerCapabilitiesType, UaNodeIds.ServerCapabilities);
        AddObject(nodes, references, UaNodeIds.HistoryServerCapabilitiesAggregateFunctions, "AggregateFunctions", UaNodeIds.FolderType, UaNodeIds.HistoryServerCapabilities);
        AddObject(nodes, references, UaNodeIds.HistoryServerCapabilitiesTypeAggregateFunctions, "AggregateFunctions", UaNodeIds.FolderType, UaNodeIds.HistoryServerCapabilitiesType);
        AddObject(nodes, references, UaNodeIds.HistoricalDataConfigurationTypeAggregateConfiguration, "AggregateConfiguration", UaNodeIds.AggregateConfigurationType, UaNodeIds.HistoricalDataConfigurationType);
        AddObject(nodes, references, UaNodeIds.HistoricalDataConfigurationTypeAggregateFunctions, "AggregateFunctions", UaNodeIds.FolderType, UaNodeIds.HistoricalDataConfigurationType);
        AddProperty(nodes, references, UaNodeIds.HistoricalDataConfigurationTypeStepped, "Stepped", UaVariant.FromBoolean(false), UaNodeIds.HistoricalDataConfigurationType);
        AddAggregateConfiguration(nodes, references, UaNodeIds.AggregateConfigurationType,
            UaNodeIds.AggregateConfigurationTypeTreatUncertainAsBad, UaNodeIds.AggregateConfigurationTypePercentDataBad,
            UaNodeIds.AggregateConfigurationTypePercentDataGood, UaNodeIds.AggregateConfigurationTypeUseSlopedExtrapolation);
        AddAggregateConfiguration(nodes, references, UaNodeIds.HistoricalDataConfigurationTypeAggregateConfiguration,
            UaNodeIds.HistoricalDataConfigurationTypeAggregateConfigurationTreatUncertainAsBad, UaNodeIds.HistoricalDataConfigurationTypeAggregateConfigurationPercentDataBad,
            UaNodeIds.HistoricalDataConfigurationTypeAggregateConfigurationPercentDataGood, UaNodeIds.HistoricalDataConfigurationTypeAggregateConfigurationUseSlopedExtrapolation);
        AddProperty(nodes, references, UaNodeIds.ServerCapabilitiesMinSupportedSampleRate, "MinSupportedSampleRate",
            UaVariant.FromDouble(subscriptions.MinimumInterval), UaNodeIds.ServerCapabilities);
        AddProperty(nodes, references, UaNodeIds.ServerCapabilitiesMaxHistoryContinuationPoints, "MaxHistoryContinuationPoints",
            new UaVariant(UaBuiltInType.UInt16, store == null ? (ushort)0 : checked((ushort)history.MaximumContinuationPoints)), UaNodeIds.ServerCapabilities);
        AddHistoryProperties(nodes, references, capabilities, history.PageSize);

        var functions = new HashSet<UaNodeId>();
        foreach (var identifier in UaStandardAggregates.Identifiers)
        {
            var id = new UaNodeId(identifier);
            if (!UaAggregateCalculator.Supports(id) && !(id == UaNodeIds.AggregateFunctionAnnotationCount && store is IUaAnnotationHistoryStore)) continue;
            functions.Add(id);
            references.Add(new(UaNodeIds.ServerCapabilitiesAggregateFunctions, UaNodeIds.Organizes, id));
        }
        foreach (var id in capabilities.AggregateFunctions)
        {
            functions.Add(id);
            references.Add(new(UaNodeIds.HistoryServerCapabilitiesAggregateFunctions, UaNodeIds.Organizes, id));
        }
        foreach (var id in functions)
        {
            var name = UaStandardAggregates.GetName(id);
            if (name != null)
                nodes.Add(new UaNode(id, NodeClass.Object, new UaQualifiedName(0, name), new UaLocalizedText(name), typeDefinition: UaNodeIds.AggregateFunctionType));
            else if (!space.TryGetNode(id, out var node) || node!.NodeClass != NodeClass.Object
                || !space.IsSubtypeOf(node.TypeDefinition, UaNodeIds.AggregateFunctionType))
                throw new UaException(UaStatusCodes.BadAggregateNotSupported, "A custom aggregate capability requires an installed AggregateFunctionType object.");
        }
        UaHistoricalConfigurationModel.Append(space, store, capabilities, nodes, references);
        if (space.TryGetNode(UaRoleIds.RoleSetType, out _))
            UaRoleManager.AppendCapabilityDeclarations(nodes, references);
        space.ApplyUpdate(new UaAddressSpaceUpdate(nodes, addedReferences: references));
        return capabilities;
    }

    /// <summary>标准能力值与服务准入实际预算共用来源，避免公布值和可接受请求数量不一致。</summary>
    private static void AddRuntimeProperties(List<UaNode> nodes, List<UaModelReference> references, UaSubscriptionOptions subscriptions,
        int maximumSessions, int maximumServiceOperations)
    {
        var limits = UaEncodingLimits.Default;
        var values = new (UaNodeId Id, string Name, uint Value)[] {
            (UaNodeIds.ServerCapabilitiesMaxArrayLength, "MaxArrayLength", (uint)limits.MaxArrayLength),
            (UaNodeIds.ServerCapabilitiesMaxStringLength, "MaxStringLength", (uint)limits.MaxByteStringLength),
            (UaNodeIds.ServerCapabilitiesMaxByteStringLength, "MaxByteStringLength", (uint)limits.MaxByteStringLength),
            (UaNodeIds.ServerCapabilitiesMaxSessions, "MaxSessions", (uint)maximumSessions),
            (UaNodeIds.ServerCapabilitiesMaxSubscriptions, "MaxSubscriptions", (uint)subscriptions.MaximumSubscriptions),
            (UaNodeIds.ServerCapabilitiesMaxMonitoredItems, "MaxMonitoredItems", (uint)subscriptions.MaximumMonitoredItems),
            (UaNodeIds.ServerCapabilitiesMaxSubscriptionsPerSession, "MaxSubscriptionsPerSession", (uint)subscriptions.MaximumSubscriptionsPerSession),
            (UaNodeIds.ServerCapabilitiesMaxMonitoredItemsPerSubscription, "MaxMonitoredItemsPerSubscription", (uint)subscriptions.MaximumMonitoredItemsPerSubscription),
            (UaNodeIds.ServerCapabilitiesMaxMonitoredItemsQueueSize, "MaxMonitoredItemsQueueSize", (uint)subscriptions.MaximumQueueSize),
            (UaNodeIds.ServerCapabilitiesMaxSelectClauseParameters, "MaxSelectClauseParameters", UaEvent.MaximumFields),
            (UaNodeIds.ServerCapabilitiesMaxWhereClauseParameters, "MaxWhereClauseParameters", UaEventFilterPlan.MaximumElements) };
        foreach (var value in values) AddProperty(nodes, references, value.Id, value.Name, UaVariant.FromUInt32(value.Value), UaNodeIds.ServerCapabilities);
        AddProperty(nodes, references, UaNodeIds.ServerCapabilitiesMaxBrowseContinuationPoints, "MaxBrowseContinuationPoints",
            new UaVariant(UaBuiltInType.UInt16, (ushort)UaServerConnection.MaximumBrowseContinuationPoints), UaNodeIds.ServerCapabilities);
        AddProperty(nodes, references, UaNodeIds.ServerCapabilitiesMaxQueryContinuationPoints, "MaxQueryContinuationPoints",
            new UaVariant(UaBuiltInType.UInt16, (ushort)0), UaNodeIds.ServerCapabilities);
        foreach (var value in new (UaNodeId Id, string Name, string[] Values)[] {
            (UaNodeIds.ServerCapabilitiesServerProfileArray, "ServerProfileArray", Array.Empty<string>()),
            (UaNodeIds.ServerCapabilitiesLocaleIdArray, "LocaleIdArray", new[] { "en-US" }) })
        {
            nodes.Add(new UaNode(value.Id, NodeClass.Variable, new(0, value.Name), new(value.Name), UaNodeIds.String,
                valueRank: UaValueRanks.OneDimension, typeDefinition: UaNodeIds.PropertyType,
                options: new UaNodeOptions { ValueReader = () => new(new UaVariant(UaBuiltInType.String, value.Values.AsSpan().ToArray(), true)) }));
            references.Add(new(UaNodeIds.ServerCapabilities, UaNodeIds.HasProperty, value.Id));
        }
        AddType(nodes, references, UaNodeIds.OperationLimitsType, "OperationLimitsType");
        AddObject(nodes, references, UaNodeIds.ServerCapabilitiesOperationLimits, "OperationLimits", UaNodeIds.OperationLimitsType, UaNodeIds.ServerCapabilities);
        var operationLimit = (uint)maximumServiceOperations;
        foreach (var value in new (UaNodeId Id, string Name)[] {
            (UaNodeIds.ServerCapabilitiesOperationLimitsMaxNodesPerRead, "MaxNodesPerRead"),
            (UaNodeIds.ServerCapabilitiesOperationLimitsMaxNodesPerWrite, "MaxNodesPerWrite"),
            (UaNodeIds.ServerCapabilitiesOperationLimitsMaxNodesPerMethodCall, "MaxNodesPerMethodCall"),
            (UaNodeIds.ServerCapabilitiesOperationLimitsMaxNodesPerBrowse, "MaxNodesPerBrowse"),
            (UaNodeIds.ServerCapabilitiesOperationLimitsMaxNodesPerRegisterNodes, "MaxNodesPerRegisterNodes"),
            (UaNodeIds.ServerCapabilitiesOperationLimitsMaxNodesPerTranslateBrowsePathsToNodeIds, "MaxNodesPerTranslateBrowsePathsToNodeIds"),
            (UaNodeIds.ServerCapabilitiesOperationLimitsMaxNodesPerNodeManagement, "MaxNodesPerNodeManagement"),
            (UaNodeIds.ServerCapabilitiesOperationLimitsMaxMonitoredItemsPerCall, "MaxMonitoredItemsPerCall"),
            (UaNodeIds.ServerCapabilitiesOperationLimitsMaxNodesPerHistoryReadData, "MaxNodesPerHistoryReadData"),
            (UaNodeIds.ServerCapabilitiesOperationLimitsMaxNodesPerHistoryReadEvents, "MaxNodesPerHistoryReadEvents"),
            (UaNodeIds.ServerCapabilitiesOperationLimitsMaxNodesPerHistoryUpdateData, "MaxNodesPerHistoryUpdateData"),
            (UaNodeIds.ServerCapabilitiesOperationLimitsMaxNodesPerHistoryUpdateEvents, "MaxNodesPerHistoryUpdateEvents") })
            AddProperty(nodes, references, value.Id, value.Name, UaVariant.FromUInt32(operationLimit), UaNodeIds.ServerCapabilitiesOperationLimits);
    }

    /// <summary>
    /// 只复制显式声明；可选事件和注释合同缺失时拒绝矛盾能力，未知provider不被推断为内置存储。
    /// </summary>
    private static UaHistoryCapabilities Capture(IUaHistoryStore? store)
    {
        if (store is not IUaHistoryCapabilitiesProvider provider) return new UaHistoryCapabilities();
        var source = provider.Capabilities ?? throw new ArgumentException("A history capability declaration is required.", nameof(store));
        if ((source.AccessHistoryEvents || source.InsertEvent || source.ReplaceEvent || source.UpdateEvent || source.DeleteEvent)
            && store is not IUaEventHistoryStore || source.InsertAnnotation && store is not IUaAnnotationHistoryStore)
            throw new ArgumentException("History capabilities require their corresponding event and annotation provider contracts.", nameof(store));
        if (source.AggregateFunctions == null || source.AggregateFunctions.Count > MaximumAggregateFunctions)
            throw new ArgumentException("The history aggregate capability list is missing or exceeds its limit.", nameof(store));
        var identifiers = new UaNodeId[source.AggregateFunctions.Count];
        var distinct = new HashSet<UaNodeId>();
        for (var index = 0; index < identifiers.Length; index++)
        {
            var id = source.AggregateFunctions[index];
            if (id.IsNull || !distinct.Add(id))
                throw new ArgumentException("History aggregate capability identities must be non-null and unique.", nameof(store));
            if (id == UaNodeIds.AggregateFunctionAnnotationCount && store is not IUaAnnotationHistoryStore)
                throw new ArgumentException("AnnotationCount requires an annotation history provider.", nameof(store));
            identifiers[index] = id;
        }
        return source with { AggregateFunctions = Array.AsReadOnly(identifiers) };
    }

    /// <summary>
    /// 标准能力对象的类型均从BaseObjectType派生，实例类型引用由地址空间事务统一安装。
    /// </summary>
    private static void AddType(List<UaNode> nodes, List<UaModelReference> references, UaNodeId id, string name)
    {
        nodes.Add(new UaNode(id, NodeClass.ObjectType, new UaQualifiedName(0, name), new UaLocalizedText(name)));
        references.Add(new(UaNodeIds.BaseObjectType, UaNodeIds.HasSubtype, id));
    }

    /// <summary>
    /// 所有组件关系都使用标准HasComponent，函数目录的成员另用Organizes，不能混淆层次语义。
    /// </summary>
    internal static void AddObject(List<UaNode> nodes, List<UaModelReference> references, UaNodeId id, string name, UaNodeId type, UaNodeId parent)
    {
        nodes.Add(new UaNode(id, NodeClass.Object, new UaQualifiedName(0, name), new UaLocalizedText(name), typeDefinition: type));
        references.Add(new(parent, UaNodeIds.HasComponent, id));
    }

    /// <summary>
    /// 能力变量为只读标量属性，声明与实际Variant存储类型共用同一身份映射。
    /// </summary>
    internal static void AddProperty(List<UaNode> nodes, List<UaModelReference> references, UaNodeId id, string name, UaVariant value, UaNodeId parent)
    {
        var type = value.Type switch
        {
            UaBuiltInType.Boolean => UaNodeIds.Boolean,
            UaBuiltInType.Byte => UaNodeIds.Byte,
            UaBuiltInType.UInt16 => UaNodeIds.UInt16,
            UaBuiltInType.UInt32 => UaNodeIds.UInt32,
            UaBuiltInType.Double => UaNodeIds.Double,
            _ => throw new ArgumentException("Unsupported standard capability property type.", nameof(value))
        };
        nodes.Add(new UaNode(id, NodeClass.Variable, new UaQualifiedName(0, name), new UaLocalizedText(name), type,
            new UaDataValue(value), typeDefinition: UaNodeIds.PropertyType));
        references.Add(new(parent, UaNodeIds.HasProperty, id));
    }

    /// <summary>
    /// 聚合类型的缺省字段与运行时默认合同一致，子对象声明不能省略自身的四个品质属性。
    /// </summary>
    internal static void AddAggregateConfiguration(List<UaNode> nodes, List<UaModelReference> references, UaNodeId parent,
        UaNodeId uncertain, UaNodeId bad, UaNodeId good, UaNodeId extrapolation, UaAggregateOptions? configuration = null)
    {
        configuration ??= new UaAggregateOptions();
        AddProperty(nodes, references, uncertain, "TreatUncertainAsBad", UaVariant.FromBoolean(configuration.TreatUncertainAsBad), parent);
        AddProperty(nodes, references, bad, "PercentDataBad", new UaVariant(UaBuiltInType.Byte, configuration.PercentDataBad), parent);
        AddProperty(nodes, references, good, "PercentDataGood", new UaVariant(UaBuiltInType.Byte, configuration.PercentDataGood), parent);
        AddProperty(nodes, references, extrapolation, "UseSlopedExtrapolation", UaVariant.FromBoolean(configuration.UseSlopedExtrapolation), parent);
    }

    /// <summary>
    /// 实例属性与类型声明使用各自标准身份；页数取服务器与provider的共同上限，未启用读取时公布零。
    /// </summary>
    private static void AddHistoryProperties(List<UaNode> nodes, List<UaModelReference> references, UaHistoryCapabilities capabilities, int pageSize)
    {
        var properties = new (UaNodeId Instance, UaNodeId Declaration, string Name, UaVariant Value)[]
        {
            (UaNodeIds.HistoryServerCapabilitiesAccessHistoryDataCapability, UaNodeIds.HistoryServerCapabilitiesTypeAccessHistoryDataCapability, "AccessHistoryDataCapability", UaVariant.FromBoolean(capabilities.AccessHistoryData)),
            (UaNodeIds.HistoryServerCapabilitiesAccessHistoryEventsCapability, UaNodeIds.HistoryServerCapabilitiesTypeAccessHistoryEventsCapability, "AccessHistoryEventsCapability", UaVariant.FromBoolean(capabilities.AccessHistoryEvents)),
            (UaNodeIds.HistoryServerCapabilitiesInsertDataCapability, UaNodeIds.HistoryServerCapabilitiesTypeInsertDataCapability, "InsertDataCapability", UaVariant.FromBoolean(capabilities.InsertData)),
            (UaNodeIds.HistoryServerCapabilitiesReplaceDataCapability, UaNodeIds.HistoryServerCapabilitiesTypeReplaceDataCapability, "ReplaceDataCapability", UaVariant.FromBoolean(capabilities.ReplaceData)),
            (UaNodeIds.HistoryServerCapabilitiesUpdateDataCapability, UaNodeIds.HistoryServerCapabilitiesTypeUpdateDataCapability, "UpdateDataCapability", UaVariant.FromBoolean(capabilities.UpdateData)),
            (UaNodeIds.HistoryServerCapabilitiesDeleteRawCapability, UaNodeIds.HistoryServerCapabilitiesTypeDeleteRawCapability, "DeleteRawCapability", UaVariant.FromBoolean(capabilities.DeleteRaw)),
            (UaNodeIds.HistoryServerCapabilitiesDeleteAtTimeCapability, UaNodeIds.HistoryServerCapabilitiesTypeDeleteAtTimeCapability, "DeleteAtTimeCapability", UaVariant.FromBoolean(capabilities.DeleteAtTime)),
            (UaNodeIds.HistoryServerCapabilitiesInsertEventCapability, UaNodeIds.HistoryServerCapabilitiesTypeInsertEventCapability, "InsertEventCapability", UaVariant.FromBoolean(capabilities.InsertEvent)),
            (UaNodeIds.HistoryServerCapabilitiesReplaceEventCapability, UaNodeIds.HistoryServerCapabilitiesTypeReplaceEventCapability, "ReplaceEventCapability", UaVariant.FromBoolean(capabilities.ReplaceEvent)),
            (UaNodeIds.HistoryServerCapabilitiesUpdateEventCapability, UaNodeIds.HistoryServerCapabilitiesTypeUpdateEventCapability, "UpdateEventCapability", UaVariant.FromBoolean(capabilities.UpdateEvent)),
            (UaNodeIds.HistoryServerCapabilitiesDeleteEventCapability, UaNodeIds.HistoryServerCapabilitiesTypeDeleteEventCapability, "DeleteEventCapability", UaVariant.FromBoolean(capabilities.DeleteEvent)),
            (UaNodeIds.HistoryServerCapabilitiesInsertAnnotationCapability, UaNodeIds.HistoryServerCapabilitiesTypeInsertAnnotationCapability, "InsertAnnotationCapability", UaVariant.FromBoolean(capabilities.InsertAnnotation)),
            (UaNodeIds.HistoryServerCapabilitiesServerTimestampSupported, UaNodeIds.HistoryServerCapabilitiesTypeServerTimestampSupported, "ServerTimestampSupported", UaVariant.FromBoolean(capabilities.ServerTimestampSupported)),
            (UaNodeIds.HistoryServerCapabilitiesMaxReturnDataValues, UaNodeIds.HistoryServerCapabilitiesTypeMaxReturnDataValues, "MaxReturnDataValues", UaVariant.FromUInt32(capabilities.AccessHistoryData ? PageLimit(pageSize, capabilities.MaxReturnDataValues) : 0)),
            (UaNodeIds.HistoryServerCapabilitiesMaxReturnEventValues, UaNodeIds.HistoryServerCapabilitiesTypeMaxReturnEventValues, "MaxReturnEventValues", UaVariant.FromUInt32(capabilities.AccessHistoryEvents ? PageLimit(pageSize, capabilities.MaxReturnEventValues) : 0))
        };
        foreach (var property in properties)
        {
            AddProperty(nodes, references, property.Instance, property.Name, property.Value, UaNodeIds.HistoryServerCapabilities);
            AddProperty(nodes, references, property.Declaration, property.Name,
                property.Value.Type == UaBuiltInType.Boolean ? UaVariant.FromBoolean(false) : UaVariant.FromUInt32(0), UaNodeIds.HistoryServerCapabilitiesType);
        }
    }

    /// <summary>
    /// 零provider上限表示未额外限制，实际响应仍必须遵守服务器有界页大小。
    /// </summary>
    internal static uint PageLimit(int serverLimit, uint providerLimit) => providerLimit == 0 ? (uint)serverLimit : Math.Min((uint)serverLimit, providerLimit);
}
