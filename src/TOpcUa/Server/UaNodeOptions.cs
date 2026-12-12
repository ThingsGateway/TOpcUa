using System;

using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>
/// 节点的可选标准元数据；节点在安装时复制可变维度，普通节点不额外创建此配置。
/// </summary>
public sealed record UaNodeOptions : IUaNodeState
{
    /// <summary>初始配置直接充当节点状态，共享配置的节点无需额外分配状态包装。</summary>
    UaNodeOptions IUaNodeState.Options => this;

    /// <summary>NodeSet模型默认权限保留来源，不展平成显式节点权限；当前命名空间声明可覆盖它。</summary>
    internal UaRolePermissions? ModelRolePermissions { get; init; }
    /// <summary>NodeSet模型默认限制与节点显式零值分别保存，运行时命名空间配置可实时替换默认。</summary>
    internal AccessRestrictionType? ModelAccessRestrictions { get; init; }

    /// <summary>少量标准动态变量在通过访问检查后按需取值，回调在节点值锁外执行，返回的正文须在本次编码期间保持稳定。</summary>
    internal Func<UaDataValue>? ValueReader { get; init; }
    /// <summary>诊断正文按已经验证的逻辑会话和构造时固定的浏览名称读取；可信宿主传入空上下文，线上重命名不改变字段绑定。</summary>
    internal Func<UaAuthorizationContext?, string?, UaDataValue>? ContextValueReader { get; init; }
    /// <summary>实例诊断在标准角色权限之外检查拥有会话，Browse、采样与重传共用当前合同。</summary>
    internal Func<UaAuthorizationContext, PermissionType, uint>? ContextAccess { get; init; }
    /// <summary>受控标准变量在常规类型、范围和写权限校验后提交业务值，返回状态决定本次写入是否成功。</summary>
    internal Func<UaVariant, uint>? ValueWriter { get; init; }
    /// <summary>标准管理属性在业务提交前复核原认证代次，可信宿主写入的上下文为空。</summary>
    internal Func<UaVariant, UaAuthorizationContext?, uint>? ContextValueWriter { get; init; }
    /// <summary>
    /// 异步处理经过类型与权限校验的变量写入；成功后提交独立值快照，失败保持节点原值。
    /// 委托在节点及模型锁外执行，返回前应完成真实业务写入并遵守请求取消。
    /// </summary>
    public UaValueWriteHandler? ValueWriterAsync { get; init; }
    /// <summary>诊断动态节点随会话重建，不参与持久订阅绑定的应用模型签名。</summary>
    internal bool VolatileDiagnostics { get; init; }
    /// <summary>条件根节点的过滤保留策略供共享事件和检查点复用，不向普通节点增加固定字段。</summary>
    internal bool ConditionFilteredRetain { get; init; }

    /// <summary>
    /// 未提供说明时沿用显示名；显式空说明仍保持为空。
    /// </summary>
    public UaLocalizedText? Description { get; init; }

    /// <summary>
    /// 声明允许修改的属性位，实际协议写入仍执行对应类型和权限校验。
    /// </summary>
    public uint WriteMask { get; init; }

    /// <summary>
    /// 当前静态用户合同允许修改的属性位，不能超过总体掩码。
    /// </summary>
    public uint UserWriteMask { get; init; }

    /// <summary>
    /// 抽象类型只能用于继承，不能作为新实例的直接类型定义。
    /// </summary>
    public bool IsAbstract { get; init; }

    /// <summary>
    /// 引用类型是否对称，反向浏览仍保留引用的显式方向。
    /// </summary>
    public bool Symmetric { get; init; }

    /// <summary>
    /// 非对称引用类型的反向本地化名称。
    /// </summary>
    public UaLocalizedText InverseName { get; init; }

    /// <summary>
    /// 视图是否承诺没有层级循环。
    /// </summary>
    public bool ContainsNoLoops { get; init; }

    /// <summary>
    /// 变量每一维的最大长度，零表示未指定该维上限。
    /// </summary>
    public uint[]? ArrayDimensions { get; init; }

    /// <summary>
    /// 变量的标准访问位；缺省值从节点的 writable 参数推导。
    /// </summary>
    public AccessLevelType? AccessLevel { get; init; }

    /// <summary>
    /// 用户访问位与总体访问位求交，缺省时沿用总体能力。
    /// </summary>
    public AccessLevelType? UserAccessLevel { get; init; }

    /// <summary>
    /// 最小采样间隔，单位毫秒；负一表示未知，零表示连续采样，其余必须为有限正数。
    /// </summary>
    public double MinimumSamplingInterval { get; init; }

    /// <summary>
    /// 变量是否正在归档，历史读写由实际历史存储能力决定。
    /// </summary>
    public bool Historizing { get; init; }

    /// <summary>
    /// 未绑定方法声明的可执行属性；有业务绑定时使用绑定的当前状态。
    /// </summary>
    public bool Executable { get; init; }

    /// <summary>
    /// 未绑定方法声明的用户执行属性，不能超过总体执行能力。
    /// </summary>
    public bool UserExecutable { get; init; }

    /// <summary>
    /// 节点角色的标准权限声明，安装时深复制并合并同角色；空或缺省使用服务器默认值。
    /// </summary>
    public RolePermissionType[]? RolePermissions { get; init; }

    /// <summary>
    /// 节点第二层用户角色限制，按相同RoleId与RolePermissions求交。
    /// </summary>
    public RolePermissionType[]? UserRolePermissions { get; init; }

    /// <summary>
    /// 显式签名、加密或会话限制；null采用自定义命名空间默认，零明确不要求附加模式。
    /// </summary>
    public AccessRestrictionType? AccessRestrictions { get; init; }

    /// <summary>运行时事件能力与监控、历史服务共用，缺省沿用宿主构造声明。</summary>
    internal EventNotifierType? EventNotifierOverride { get; init; }

    /// <summary>线上变量声明修改的类型身份，缺省采用构造时声明。</summary>
    internal UaNodeId? DataTypeOverride { get; init; }

    /// <summary>声明秩的覆写与类型、维度通过同一独占快照发布。</summary>
    internal int? ValueRankOverride { get; init; }

    /// <summary>空扩展对象明确表示清除定义，与未覆写的null配置区分。</summary>
    internal UaExtensionObject? DataTypeDefinitionOverride { get; init; }
}
