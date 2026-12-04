using System;

namespace TGateway.OpcUa;

/// <summary>
/// 标准单项节点管理的栈上提交作用域，根调用成功后才发布变更，释放时先交还模型锁再发送通知。
/// </summary>
internal readonly struct UaSingleModelMutation : IDisposable
{
    /// <summary>
    /// 暂存图使用空作用域，不接纳第二套提交或改写共享节点。
    /// </summary>
    private readonly UaAddressSpace? _space;

    /// <summary>
    /// 嵌套业务调用只借用已有提交，不能提前确认或发送外层批次。
    /// </summary>
    private readonly bool _root;

    /// <summary>
    /// 地址空间已经按固定顺序取得两把锁，值类型自身不分配回调或堆上事务对象。
    /// </summary>
    internal UaSingleModelMutation(UaAddressSpace space, bool root)
    {
        _space = space;
        _root = root;
    }

    /// <summary>
    /// 只有根业务入口的成功结果可以确认已收集的图变化。
    /// </summary>
    internal void Complete() => _space?.CompleteSingleModelChange(_root);

    /// <summary>
    /// 异常和提前错误返回都会清空未确认记录，并归还本层取得的锁。
    /// </summary>
    public void Dispose() => _space?.EndSingleModelChange(_root);
}
