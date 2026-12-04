using System;
using System.Threading;
using System.Threading.Tasks;

namespace TGateway.OpcUa;

/// <summary>
/// 一个服务器独占的订阅检查点存储；成功保存原子替换前次完整正文，存储生命周期仍归宿主拥有。
/// </summary>
public interface IUaDurableSubscriptionStore
{
    /// <summary>
    /// 返回调用者独占的最后提交正文；尚无检查点时为空，不向调用者借出存储内部可变数组。
    /// </summary>
    ValueTask<ReadOnlyMemory<byte>> LoadAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// 等待完整正文提交；完成前只借用输入内存，失败或提交前取消保留前次检查点。
    /// </summary>
    ValueTask SaveAsync(ReadOnlyMemory<byte> checkpoint, CancellationToken cancellationToken = default);
}
