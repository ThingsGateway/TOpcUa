using System.Threading.Tasks;

namespace TGateway.OpcUa;

/// <summary>
/// 同一注册与分类的有界刷新资格，重复事件合并为后继读取，资格和在途计数一起归注册层释放。
/// </summary>
internal sealed class UaAliasRefreshRequest(UaAliasStoreRegistration registration, UaNodeId categoryId, UaAliasStoreOperation operation)
{
    /// <summary>
    /// 请求始终属于确切注册代次，不在替代后转发给新所有者。
    /// </summary>
    internal UaAliasStoreRegistration Registration { get; } = registration;

    /// <summary>
    /// 仅物化指定分类的直接成员，不把后代重复加入模型。
    /// </summary>
    internal UaNodeId CategoryId { get; } = categoryId;

    /// <summary>
    /// 入队即计入停机排空，不能把尚未开始的任务遗留到服务器释放后。
    /// </summary>
    internal UaAliasStoreOperation Operation { get; } = operation;

    /// <summary>
    /// 所有合并事件共享完成信号，异步继续在注册短锁之外执行。
    /// </summary>
    internal TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// 消费者已捕获请求后不再重复领取，外部I/O始终发生在注册锁之外。
    /// </summary>
    internal bool Running { get; set; }

    /// <summary>
    /// 读取期间的新事件保留后继资格，旧快照被拒绝后仍能自动追上最新数据。
    /// </summary>
    internal bool Dirty { get; set; }
}
