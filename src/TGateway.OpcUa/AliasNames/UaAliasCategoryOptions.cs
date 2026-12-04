namespace TGateway.OpcUa;

/// <summary>
/// 一个分类的固定身份和可选Part17能力；安装后由目录保存独占声明，不改变其他分类。
/// </summary>
public sealed record UaAliasCategoryOptions
{
    /// <summary>
    /// 自定义分类必须使用已注册的非零命名空间。
    /// </summary>
    public required UaNodeId Id { get; init; }

    /// <summary>
    /// 分类的限定浏览名，线上新增别名采用相同名称命名空间。
    /// </summary>
    public required UaQualifiedName BrowseName { get; init; }

    /// <summary>
    /// 所属分类；默认组织在标准Aliases下，搜索会包含全部后代。
    /// </summary>
    public UaNodeId ParentId { get; init; } = UaNodeIds.Aliases;

    /// <summary>
    /// 是否发布包含目标服务器和分类身份的详细搜索。
    /// </summary>
    public bool FindAliasVerbose { get; init; } = true;

    /// <summary>
    /// 是否发布和允许线上新增方法；可信宿主装配也遵守该能力声明。
    /// </summary>
    public bool AddAliases { get; init; } = true;

    /// <summary>
    /// 是否发布和允许线上删除方法。
    /// </summary>
    public bool DeleteAliases { get; init; } = true;

    /// <summary>
    /// 是否发布可监控的VersionTime变更属性。
    /// </summary>
    public bool LastChange { get; init; } = true;

    /// <summary>
    /// 线上变更默认要求SecurityAdmin角色和加密通道，不改变读取方法的可见性。
    /// </summary>
    public bool RequireSecurityAdminForMutations { get; init; } = true;

    /// <summary>
    /// 是否物化可浏览的AliasNameType对象及目标引用。
    /// </summary>
    public bool MaterializeNodes { get; init; } = true;

    /// <summary>
    /// 关闭时保留首次物化快照，后续查询仍读取当前目录。
    /// </summary>
    public bool RefreshNodesOnChange { get; init; } = true;
}
