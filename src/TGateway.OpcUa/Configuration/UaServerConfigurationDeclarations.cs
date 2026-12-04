using System;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>配置属性的标准双身份及准确类型、秩，供生成目录和运行时模型共用。</summary>
internal readonly record struct UaServerConfigurationField(string Name, UaNodeId DeclarationId, UaNodeId InstanceId, Argument Argument, bool Optional);

/// <summary>事务诊断的标准类型、声明或实例布局，字段类型和秩在编译期确定。</summary>
internal readonly record struct UaServerConfigurationDiagnosticLayout(string Name, UaNodeId Id, UaServerConfigurationField[] Fields);

/// <summary>证书组拒绝列表的声明或实例身份，输出签名直接复用源生成的标准方法合同。</summary>
internal readonly record struct UaServerConfigurationGroupRejectedMethod(string Name, UaNodeId Owner, UaNodeId MethodId, UaNodeId OutputId, Argument[] Outputs);

/// <summary>当前或最近一次配置事务的独占诊断快照；错误正文不包含私钥、密码、CSR或本地文件路径。</summary>
public sealed record UaConfigurationTransactionDiagnostics(DateTime StartTime, DateTime EndTime, uint Result,
    UaNodeId[] AffectedTrustLists, UaNodeId[] AffectedCertificateGroups, TransactionErrorType[] Errors)
{
    /// <summary>尚未开始过事务时为false，对应标准六字段的BadOutOfService品质。</summary>
    public bool HasStarted { get; init; }
    /// <summary>事务尚未完成时为true，此时Result字段的品质为BadInvalidState。</summary>
    public bool IsActive { get; init; }
}

/// <summary>配置方法的声明、实例、有序参数及加密要求，不由CLR反射恢复签名。</summary>
internal readonly record struct UaServerConfigurationMethod(string Name, UaNodeId TypeId, UaNodeId InputTypeId, UaNodeId OutputTypeId, UaNodeId DeclarationId, UaNodeId InputDeclarationId, UaNodeId OutputDeclarationId,
    UaNodeId InstanceId, UaNodeId InputInstanceId, UaNodeId OutputInstanceId, Argument[] Inputs, Argument[] Outputs, bool Encrypted);

/// <summary>GetCertificates的标准平行输出，每个证书与同位置的证书类型对应。</summary>
public sealed record UaConfiguredCertificates(UaNodeId[] CertificateTypeIds, byte[][] Certificates);

/// <summary>服务器公开的在线配置能力；这些属性不表示当前用户已获管理权限。</summary>
public sealed record UaServerConfigurationCapabilities(string[] ServerCapabilities, string[] SupportedPrivateKeyFormats, uint MaximumTrustListSize, bool MulticastDnsEnabled)
{
    /// <summary>标准应用URI与端点发现及应用证书SAN使用同一身份。</summary>
    public string? ApplicationUri { get; init; }
    /// <summary>产品URI来自宿主产品信息，与应用实例URI分开。</summary>
    public string? ProductUri { get; init; }
    /// <summary>独立服务器的标准角色，按ApplicationType枚举在线传输。</summary>
    public ApplicationType? ApplicationType { get; init; }
    /// <summary>远端公开的本地化应用名称，返回的数组由本次响应拥有。</summary>
    public UaLocalizedText[] ApplicationNames { get; init; } = System.Array.Empty<UaLocalizedText>();
    /// <summary>是否声明硬件私钥存储；当前软件私钥实现返回false。</summary>
    public bool? HasSecureElement { get; init; }
    /// <summary>远端是否声明会话隔离及原子配置提交，缺失时保持未知。</summary>
    public bool? SupportsTransactions { get; init; }
    /// <summary>显式宿主报告的应用配置阶段，远端未提供此可选属性时为空。</summary>
    public bool? InApplicationSetup { get; init; }
}
