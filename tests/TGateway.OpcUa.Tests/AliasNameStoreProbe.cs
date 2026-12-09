using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 测试拥有的真实内存后端及可控I/O边界，数据操作使用另一独立目录而不访问生产私有状态。
/// </summary>
internal sealed class AliasNameStoreProbe : IUaAliasStore
{
    /// <summary>
    /// 后端目录归测试单独的服务器拥有，前端服务器不能代为释放它。
    /// </summary>
    private readonly UaAliasManager _backend;

    /// <summary>
    /// 所有者声明列表可由测试改变，以证明注册层保存了自己的副本。
    /// </summary>
    public IReadOnlyList<UaNodeId> Categories { get; set; }

    /// <summary>
    /// 贡献者在调用时重新判断的实际分类集合。
    /// </summary>
    internal HashSet<UaNodeId> Coverage { get; } = new();

    /// <summary>
    /// 后端变更通知使用结构化事件，与诊断文字完全独立。
    /// </summary>
    public event EventHandler<UaAliasStoreChangedEventArgs>? Changed
    {
        add { _changed += value; }
        remove
        {
            Unsubscriptions++;
            UnsubscribeHandler?.Invoke(Unsubscriptions);
            if (FailUnsubscribe) throw new InvalidOperationException("The alias test backend could not unsubscribe.");
            _changed -= value;
        }
    }

    /// <summary>
    /// 测试自有事件存储，用订阅数量核实全部租约是否确实清理。
    /// </summary>
    private EventHandler<UaAliasStoreChangedEventArgs>? _changed;

    /// <summary>
    /// 模拟宿主事件访问器清理失败，不依赖异常日志或反射执行。
    /// </summary>
    internal bool FailUnsubscribe { get; set; }

    /// <summary>
    /// 在测试拥有的解绑访问器中安排并发交错，验证重复清理与停机排空。
    /// </summary>
    internal Action<int>? UnsubscribeHandler { get; set; }

    /// <summary>
    /// 失败解绑也计入调用次数，验证停止不会因第一项异常而漏掉其余后端。
    /// </summary>
    internal int Unsubscriptions { get; private set; }

    /// <summary>
    /// 读取测试自有事件元数据，不执行业务私有成员。
    /// </summary>
    internal int Subscribers => _changed?.GetInvocationList().Length ?? 0;

    /// <summary>
    /// 在已完成读取后才暂停响应，可确定复现替代注册与停止排空，而不依赖任意延时。
    /// </summary>
    internal Func<UaNodeId, CancellationToken, ValueTask<IReadOnlyList<UaAliasDefinition>>>? ReadHandler { get; set; }

    /// <summary>
    /// 注入损坏状态数组或后端业务错误，仍经过正式增删分派入口。
    /// </summary>
    internal Func<UaNodeId, string[], UaExpandedNodeId[], CancellationToken, ValueTask<uint[]>>? MutationHandler { get; set; }

    /// <summary>
    /// 记录增删实际执行次数，贡献者和未知结果重放的错误都会被业务断言识别。
    /// </summary>
    internal int Mutations { get; private set; }

    /// <summary>
    /// 版本元数据的故障必须发生在注册发布前，不让失败注册丢失旧所有者。
    /// </summary>
    internal Func<UaNodeId, uint?>? VersionHandler { get; set; }

    /// <summary>
    /// 保存后端收到的输入数组，用于验证注册层交付了独占副本。
    /// </summary>
    internal string[]? ReceivedNames { get; private set; }

    /// <summary>
    /// 固定测试后端，分类节点由相应服务器显式安装。
    /// </summary>
    internal AliasNameStoreProbe(UaAliasManager backend, params UaNodeId[] categories)
    {
        _backend = backend; Categories = categories; Coverage.UnionWith(categories);
    }

    /// <summary>
    /// 贡献者可以动态退出某分类，不影响其余所有者。
    /// </summary>
    public bool OwnsCategory(UaNodeId categoryId) => Coverage.Contains(categoryId);

    /// <summary>
    /// 后端版本来自真实成功批次，不用测试直接写入前端目录。
    /// </summary>
    public uint? GetLastChange(UaNodeId categoryId) => VersionHandler != null ? VersionHandler(categoryId) : _backend.GetLastChange(categoryId);

    /// <summary>
    /// 当前测试的后端分类是平铺的，直接成员转为不可变快照后交给前端统一搜索。
    /// </summary>
    public ValueTask<IReadOnlyList<UaAliasDefinition>> ReadAliasesAsync(UaNodeId categoryId, CancellationToken cancellationToken = default)
    {
        if (ReadHandler != null) return ReadHandler(categoryId, cancellationToken);
        IReadOnlyList<UaAliasDefinition> values = _backend.FindAliasVerbose(categoryId, "%", cancellationToken: cancellationToken)
            .Select(alias => new UaAliasDefinition(alias.AliasName, UaNodeIds.AliasFor, alias.ReferencedNodes!, alias.ServerUris!)).ToArray();
        return ValueTask.FromResult(values);
    }

    /// <summary>
    /// 正常路径产生真实映射和版本，故障路径由测试可控回调决定，不修改前端内部状态。
    /// </summary>
    public ValueTask<uint[]> AddAliasesAsync(UaNodeId categoryId, string[] names, UaExpandedNodeId[] targets, string[]? servers,
        UaNodeId referenceType, CancellationToken cancellationToken = default)
    {
        Mutations++; ReceivedNames = names;
        if (MutationHandler != null) return MutationHandler(categoryId, names, targets, cancellationToken);
        var result = _backend.AddAliases(categoryId, names, targets, servers, referenceType, cancellationToken); Emit(categoryId);
        return ValueTask.FromResult(result);
    }

    /// <summary>
    /// 删除在后端真实提交并通知版本，贡献者被错误分派时执行计数会暴露问题。
    /// </summary>
    public ValueTask<uint[]> DeleteAliasesAsync(UaNodeId categoryId, string[] names, UaExpandedNodeId[] targets, CancellationToken cancellationToken = default)
    {
        Mutations++; ReceivedNames = names;
        if (MutationHandler != null) return MutationHandler(categoryId, names, targets, cancellationToken);
        var result = _backend.DeleteAliases(categoryId, names, targets, cancellationToken); Emit(categoryId);
        return ValueTask.FromResult(result);
    }

    /// <summary>
    /// 触发正式变更事件，默认携带后端当前版本；显式值用于检查旧代事件和精确传播。
    /// </summary>
    internal void Emit(UaNodeId categoryId, uint? version = null)
        => _changed?.Invoke(this, new(categoryId, version ?? _backend.GetLastChange(categoryId)));
}
