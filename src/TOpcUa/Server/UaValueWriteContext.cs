namespace TOpcUa;

/// <summary>
/// 单次变量业务写入的已验证身份和独占输入；数组与扩展正文由委托拥有，不与节点提交值共享。
/// </summary>
public readonly record struct UaValueWriteContext
{
    /// <summary>本次校验通过的原变量身份，等待期间同编号替换不会取得旧请求的提交资格。</summary>
    public required UaNodeId NodeId { get; init; }

    /// <summary>委托独占的请求值快照，保留原品质和源时标；成功后的节点值使用另一份独立存储。</summary>
    public required UaDataValue Value { get; init; }

    /// <summary>请求选区；为空表示写完整值，非空时Value仅包含该选区的替换值。</summary>
    public UaNumericRange? IndexRange { get; init; }

    /// <summary>服务已经验证的当前会话主体，可信本地调用为空，不暴露密码或内部授权状态。</summary>
    public UaAuthenticatedUser? User { get; init; }

    /// <summary>节点宿主提供的关联对象，仅供本地回调定位业务状态，不从客户端请求读取。</summary>
    public object? State { get; init; }
}
