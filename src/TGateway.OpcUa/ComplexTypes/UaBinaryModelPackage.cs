using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;

namespace TGateway.OpcUa;

/// <summary>
/// 一次完整导出的业务模型包，按 URI 分离 NodeSet 与 BSD，允许不同命名空间声明同名类型。
/// </summary>
public sealed class UaBinaryModelPackage
{
    /// <summary>
    /// 导出器移交本轮独占的 UTF-8 数组，调用方只能通过只读目录与内存视图消费。
    /// </summary>
    internal UaBinaryModelPackage(Dictionary<string, ReadOnlyMemory<byte>> nodeSets,
        Dictionary<string, ReadOnlyMemory<byte>> dictionaries)
    {
        NodeSets = new ReadOnlyDictionary<string, ReadOnlyMemory<byte>>(nodeSets);
        Dictionaries = new ReadOnlyDictionary<string, ReadOnlyMemory<byte>>(dictionaries);
    }

    /// <summary>
    /// 每个业务 URI 对应一个标准 NodeSet2 文档，提供真实类型、编码和 EnumValues 身份。
    /// </summary>
    public IReadOnlyDictionary<string, ReadOnlyMemory<byte>> NodeSets { get; }

    /// <summary>
    /// 每个业务 URI 对应一份 BSD 字典；所有文件必须与 NodeSet 文档一起加入 AdditionalFiles。
    /// </summary>
    public IReadOnlyDictionary<string, ReadOnlyMemory<byte>> Dictionaries { get; }
}
