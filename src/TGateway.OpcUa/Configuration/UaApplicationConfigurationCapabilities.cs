using System;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>应用配置提供者公布的真实能力，不能用正在监听的端点推测所有可配置范围。</summary>
public sealed record UaApplicationConfigurationCapabilities
{
    /// <summary>可配置网络名称；空数组明确表示宿主未公布可选网络。</summary>
    public ReadOnlyMemory<string> AvailableNetworks { get; init; }
    /// <summary>宿主允许的端口NumericRange文本，空值不限制端口集合。</summary>
    public string AvailablePorts { get; init; } = string.Empty;
    /// <summary>宿主允许配置的最大端点数，由实际配置提供者声明。</summary>
    public ushort MaxEndpoints { get; init; }
    /// <summary>宿主允许配置的最大证书组数，不替代证书组当前实例数量。</summary>
    public ushort MaxCertificateGroups { get; init; }
    /// <summary>宿主可配置的安全策略URI，独立于当前端点采用的策略。</summary>
    public ReadOnlyMemory<string> SecurityPolicyUris { get; init; }
    /// <summary>宿主能够配置的用户令牌策略，启用时复制所有可变结构。</summary>
    public ReadOnlyMemory<UserTokenPolicy> UserTokenTypes { get; init; }
    /// <summary>宿主能够配置的标准证书类型身份。</summary>
    public ReadOnlyMemory<UaNodeId> CertificateTypes { get; init; }
    /// <summary>可配置证书组的用途身份，由宿主配置数据模型解释。</summary>
    public ReadOnlyMemory<UaNodeId> CertificateGroupPurposes { get; init; }
    /// <summary>文件正文可承载的数据类型，默认是Part12应用配置结构。</summary>
    public UaNodeId SupportedDataType { get; init; } = new(UaDataTypeIds.ApplicationConfigurationDataType);
}
