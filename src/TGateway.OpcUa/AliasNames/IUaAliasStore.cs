using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace TGateway.OpcUa;

/// <summary>
/// 借用的并发安全别名后端；读取返回指定分类的直接成员，递归、LIKE、引用筛选及预算由目录统一实施。
/// 返回快照必须保持不可变，目录发布及返回给客户端前会生成独占副本。
/// </summary>
public interface IUaAliasStore
{
    /// <summary>
    /// 所有者注册时固定的分类身份，分类须先由宿主安装；贡献者可通过OwnsCategory动态声明现有分类。
    /// </summary>
    IReadOnlyList<UaNodeId> Categories { get; }

    /// <summary>
    /// 后端成功变更后通知新版本，不在事件中交付密码、会话或借出的可变目标数组。
    /// </summary>
    event EventHandler<UaAliasStoreChangedEventArgs>? Changed;

    /// <summary>
    /// 查询贡献者在当前调用时是否服务指定分类，所有者的固定声明不依赖此回调重新分配归属。
    /// </summary>
    bool OwnsCategory(UaNodeId categoryId);

    /// <summary>
    /// 当前分类版本；不支持LastChange时返回null，读取不得发起阻塞I/O。
    /// </summary>
    uint? GetLastChange(UaNodeId categoryId);

    /// <summary>
    /// 只返回本分类的直接别名及其引用类型，不包含后代；失败或取消时不返回部分成功快照。
    /// </summary>
    ValueTask<IReadOnlyList<UaAliasDefinition>> ReadAliasesAsync(UaNodeId categoryId, CancellationToken cancellationToken = default);

    /// <summary>
    /// 只变更命名分类并按输入顺序返回逐项状态，成功非空批次推进一次版本；调用方不会重放未知结果。
    /// </summary>
    ValueTask<uint[]> AddAliasesAsync(UaNodeId categoryId, string[] names, UaExpandedNodeId[] targets, string[]? servers,
        UaNodeId referenceType, CancellationToken cancellationToken = default);

    /// <summary>
    /// 删除仅作用于命名分类，状态数组精确对应请求；后端自行保证事务、容量和持久化的一致性。
    /// </summary>
    ValueTask<uint[]> DeleteAliasesAsync(UaNodeId categoryId, string[] names, UaExpandedNodeId[] targets,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// 后端快照的直接成员；目标与服务器按下标对应，缺失的尾部服务器表示本机，引用类型参与统一搜索。
/// </summary>
public sealed record UaAliasDefinition(UaQualifiedName Name, UaNodeId ReferenceType, ReadOnlyMemory<UaExpandedNodeId> Targets,
    ReadOnlyMemory<string> Servers = default);

/// <summary>
/// 后端已经完成的分类变更，Version使用标准VersionTime，注册撤销后旧事件不能更新新一代目录。
/// </summary>
public sealed class UaAliasStoreChangedEventArgs(UaNodeId categoryId, uint version) : EventArgs
{
    /// <summary>
    /// 只有仍由该注册服务的当前原分类才能接收此事件。
    /// </summary>
    public UaNodeId CategoryId { get; } = categoryId;

    /// <summary>
    /// 后端本次提交后的版本，不由注册层额外推进或改写。
    /// </summary>
    public uint Version { get; } = version;
}
