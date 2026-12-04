using System;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 独立历史 provider，宿主拥有其生命周期；会话只拥有 provider 返回的读取游标。
/// </summary>
public interface IUaHistoryStore
{
    /// <summary>
    /// 按已验证的节点身份打开稳定读取；返回游标交给调用方释放，取消不能留下隐藏的活动游标。
    /// </summary>
    ValueTask<IUaHistoryReader> OpenReaderAsync(UaNodeId nodeId, HistoryReadDetails details, CancellationToken cancellationToken = default);

    /// <summary>
    /// 执行一个节点的历史修改并返回逐值结果；已提交的值不因后继值失败而回滚或自动重放。
    /// </summary>
    ValueTask<HistoryUpdateResult> UpdateAsync(HistoryUpdateDetails details, UaHistoryUpdateContext context, CancellationToken cancellationToken = default);
}

/// <summary>
/// 当前会话的一次稳定历史读取，调用方串行读页并在完成、取消或关闭时释放。
/// </summary>
public interface IUaHistoryReader : IDisposable
{
    /// <summary>
    /// 此游标保留的正文与索引的保守字节数，在释放前保持不变，供会话执行总预算准入。
    /// </summary>
    long RetainedBytes { get; }

    /// <summary>
    /// 返回不超过指定数量的独占数据值，后继页只在 HasMore 为真时继续；读取失败后调用方释放游标。
    /// </summary>
    ValueTask<UaHistoryPage> ReadAsync(int maximumValues, CancellationToken cancellationToken = default);
}

/// <summary>
/// 历史页将数组所有权交给消费者；修改记录与数据值按相同索引对应，null 表示原始读取。
/// </summary>
public sealed record UaHistoryPage(UaDataValue[] DataValues, ModificationInfo[]? ModificationInfos, bool HasMore)
{
    /// <summary>
    /// 非null表示事件页，此时DataValues必须为空，修改记录按事件索引对应；数组所有权交给会话。
    /// </summary>
    public HistoryEventFieldList[]? Events { get; init; }
}

/// <summary>
/// 一次修改的已认证作者和 UTC 提交时间，不包含密码、签名或可变的会话对象。
/// </summary>
public readonly record struct UaHistoryUpdateContext(string? UserName, DateTime ModificationTime);
