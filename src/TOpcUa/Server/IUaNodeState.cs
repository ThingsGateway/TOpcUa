namespace TOpcUa;

/// <summary>初始配置与运行时元数据共用的只读状态，节点按单一引用捕获配置及写入资格。</summary>
internal interface IUaNodeState
{
    /// <summary>当前状态使用的稳定配置，运行时显示属性由元数据快照独立保存。</summary>
    UaNodeOptions? Options { get; }
}
