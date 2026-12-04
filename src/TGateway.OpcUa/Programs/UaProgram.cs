using System;
using System.Threading;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>独立程序调用句柄，状态、诊断和结果来自同一个状态机发布代次。</summary>
public sealed class UaProgram
{
    /// <summary>目录拥有容量和模型生命周期，句柄不拥有连接或后台任务。</summary>
    private readonly UaProgramManager _manager;
    /// <summary>通用引擎拥有全部后代状态、方法及原模型节点。</summary>
    internal UaStateMachine Machine { get; }
    /// <summary>实例是否可由客户端删除，在创建时固定。</summary>
    internal bool Deletable { get; }

    /// <summary>模型安装成功后才创建公开句柄，不提供无引擎的程序对象。</summary>
    internal UaProgram(UaProgramManager manager, UaStateMachine machine, bool deletable)
    {
        _manager = manager; Machine = machine; Deletable = deletable;
    }

    /// <summary>程序真实对象身份，可交给普通Read、Browse、Call及监控服务。</summary>
    public UaNodeId NodeId => Machine.NodeId;
    /// <summary>同一原子代次的状态及转换信息，移除、替代和停止后明确拒绝旧句柄。</summary>
    public UaStateMachineSnapshot Current => Machine.Current;
    /// <summary>实际重复开始次数，不把复位或暂停恢复计为重复执行。</summary>
    public int RecycleCount => Data.RecycleCount;
    /// <summary>诊断返回全新解码对象及独占参数正文，调用者修改不能污染后续协议读取。</summary>
    public ProgramDiagnostic2DataType Diagnostic => (ProgramDiagnostic2DataType)UaMessageEncoding.DecodeExtension((UaExtensionObject)Data.EncodedDiagnostic.Value!)!;
    /// <summary>完整最终结果的独占副本；尚未进入终态或再次开始后返回空数组。</summary>
    public UaVariant[] GetFinalResults()
    {
        var data = Data;
        if (!data.HasFinalResults) return Array.Empty<UaVariant>();
        var result = new UaVariant[data.FinalResults.Length];
        for (var index = 0; index < result.Length; index++) result[index] = UaValueOperations.Clone(data.FinalResults[index]);
        return result;
    }

    /// <summary>设备内部刺激走真实标准边沿，不伪造控制方法或客户端会话来源。</summary>
    public UaStateMachineSnapshot Transition(UaNodeId transitionId, CancellationToken cancellationToken = default)
        => Machine.Transition(transitionId, cancellationToken);

    /// <summary>按限定名访问本程序实际子机，子机仍由整棵程序统一拥有。</summary>
    public UaStateMachine GetSubmachine(UaQualifiedName name) => Machine.GetSubmachine(name);

    /// <summary>按普通组件路径获取本程序拥有的独立机器，组件转换不改变程序控制诊断。</summary>
    public UaStateMachine GetComponentMachine(params UaQualifiedName[] path) => Machine.GetComponentMachine(path);

    /// <summary>可信宿主卸载程序拥有子树；状态所属程序按整个原组退场，不受客户端Deletable策略限制。</summary>
    public void Remove() => _manager.Remove(this);

    /// <summary>读取附加数据也要经过通用实例生命周期检查，不能返回已经删除的历史成功正文。</summary>
    private UaProgramData Data => (UaProgramData)Machine.Current.Data!;
}

/// <summary>内部程序正文从不交给宿主，诊断编码和最终数组在整个发布代次中只读。</summary>
internal sealed record UaProgramData(int RecycleCount, bool Started, bool HasFinalResults, UaVariant[] FinalResults,
    DateTime FinalResultTime, ProgramDiagnostic2DataType Diagnostic, UaVariant EncodedDiagnostic,
    UaVariant InputDefinitions, UaVariant OutputDefinitions) : UaStateMachineData;
