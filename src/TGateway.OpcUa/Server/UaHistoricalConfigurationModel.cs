using System;
using System.Collections.Generic;
using System.Text;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 将provider实际采用的逐变量插值与品质策略加入同一启动事务，配置身份共享时必须具有完全相同的值。
/// </summary>
internal static class UaHistoricalConfigurationModel
{
    /// <summary>
    /// 只对显式提供配置合同的provider发布实例，不能借服务器选项推测自定义存储的行为。
    /// </summary>
    internal static void Append(UaAddressSpace space, IUaHistoryStore? store, UaHistoryCapabilities capabilities,
        List<UaNode> nodes, List<UaModelReference> references)
    {
        if (store is not IUaHistoryDataConfigurationProvider provider) return;
        var installed = new Dictionary<UaNodeId, UaHistoricalDataConfiguration>();
        var defaults = provider.DefaultDataConfiguration
            ?? throw new ArgumentException("The history provider must declare its default data configuration.", nameof(store));
        Add(defaults, installed, capabilities, nodes, references);
        foreach (var variable in space.GetHistoryVariables())
        {
            var configuration = provider.GetDataConfiguration(variable.NodeId)
                ?? throw new ArgumentException("A history variable configuration cannot be null.", nameof(store));
            Add(configuration, installed, capabilities, nodes, references);
            references.Add(new(variable.NodeId, UaNodeIds.HasHistoricalConfiguration, configuration.ConfigurationId));
        }
    }

    /// <summary>
    /// 同身份配置只安装一次，矛盾值在事务提交前拒绝；标准默认对象及业务对象都使用准确HistoricalDataConfigurationType。
    /// </summary>
    private static void Add(UaHistoricalDataConfiguration configuration, Dictionary<UaNodeId, UaHistoricalDataConfiguration> installed,
        UaHistoryCapabilities capabilities, List<UaNode> nodes, List<UaModelReference> references)
    {
        configuration.Validate();
        var id = configuration.ConfigurationId;
        if (installed.TryGetValue(id, out var existing))
        {
            if (existing != configuration)
                throw new ArgumentException("A shared history configuration identity has conflicting interpolation or quality values.", nameof(configuration));
            return;
        }
        installed.Add(id, configuration);
        nodes.Add(new UaNode(id, NodeClass.Object, new UaQualifiedName(0, "HA Configuration"), new UaLocalizedText("HA Configuration"),
            typeDefinition: UaNodeIds.HistoricalDataConfigurationType));
        references.Add(new(UaNodeIds.Server, UaNodeIds.Organizes, id));
        var standard = id == UaNodeIds.HAConfiguration;
        var aggregate = standard ? UaNodeIds.HAConfigurationAggregateConfiguration : ChildId(id, "AggregateConfiguration");
        var functions = standard ? UaNodeIds.HAConfigurationAggregateFunctions : ChildId(id, "AggregateFunctions");
        UaServerCapabilitiesModel.AddObject(nodes, references, aggregate, "AggregateConfiguration", UaNodeIds.AggregateConfigurationType, id);
        UaServerCapabilitiesModel.AddObject(nodes, references, functions, "AggregateFunctions", UaNodeIds.FolderType, id);
        foreach (var function in capabilities.AggregateFunctions) references.Add(new(functions, UaNodeIds.Organizes, function));
        UaServerCapabilitiesModel.AddProperty(nodes, references, standard ? UaNodeIds.HAConfigurationStepped : ChildId(id, "Stepped"),
            "Stepped", UaVariant.FromBoolean(configuration.Stepped), id);
        UaServerCapabilitiesModel.AddProperty(nodes, references, standard ? UaNodeIds.HAConfigurationServerTimestampSupported : ChildId(id, "ServerTimestampSupported"),
            "ServerTimestampSupported", UaVariant.FromBoolean(capabilities.ServerTimestampSupported), id);
        UaServerCapabilitiesModel.AddAggregateConfiguration(nodes, references, aggregate,
            standard ? UaNodeIds.HAConfigurationAggregateConfigurationTreatUncertainAsBad : ChildId(id, "TreatUncertainAsBad"),
            standard ? UaNodeIds.HAConfigurationAggregateConfigurationPercentDataBad : ChildId(id, "PercentDataBad"),
            standard ? UaNodeIds.HAConfigurationAggregateConfigurationPercentDataGood : ChildId(id, "PercentDataGood"),
            standard ? UaNodeIds.HAConfigurationAggregateConfigurationUseSlopedExtrapolation : ChildId(id, "UseSlopedExtrapolation"), configuration.AggregateConfiguration);
    }

    /// <summary>
    /// 完整根身份编码为十六进制后再分隔子名，避免字符串根包含路径分隔符而与其它配置子节点碰撞。
    /// </summary>
    private static UaNodeId ChildId(UaNodeId parent, string name) => new("HistoricalDataConfiguration/"
        + Convert.ToHexString(Encoding.UTF8.GetBytes(parent.ToString())) + "/" + name, parent.NamespaceIndex);
}
