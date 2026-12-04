using System;
using System.Collections.Generic;

namespace TGateway.OpcUa.Generators;

/// <summary>
/// BSD 的验证结果与 NodeSet 共用字段语义，双重声明必须具有相同布局和枚举数值。
/// </summary>
internal sealed class UaBinaryModelDefinition
{
    /// <summary>
    /// 结构种类和标量存储决定生成 codec，控制字段已在解析期间删除。
    /// </summary>
    internal readonly string Kind, Storage;

    /// <summary>
    /// 继承后的实际字段顺序，后续不再解析长度或选择器引用。
    /// </summary>
    internal readonly List<UaModelField> Fields;

    /// <summary>
    /// 枚举值保留声明宽度，显示元数据可由一致的 NodeSet 声明补充。
    /// </summary>
    internal readonly List<UaModelEnumMember> Members;

    /// <summary>
    /// 保存本轮构建拥有的布局集合，结果不跨生成轮次共享可变状态。
    /// </summary>
    internal UaBinaryModelDefinition(string kind, string storage, List<UaModelField> fields, List<UaModelEnumMember> members)
    {
        Kind = kind;
        Storage = storage;
        Fields = fields;
        Members = members;
    }

    /// <summary>
    /// 检查现代定义和 BSD 的协议布局一致，显示文字差异不改变字段或枚举的线合同。
    /// </summary>
    internal void RequireSame(string kind, string storage, List<UaModelField> fields, List<UaModelEnumMember> members)
    {
        if (Kind != kind || Kind == "Enumeration" && Storage != storage || Fields.Count != fields.Count || Members.Count != members.Count)
        {
            throw new InvalidOperationException("NodeSet Definition and BSD declare different data type layouts.");
        }
        for (var index = 0; index < Fields.Count; index++)
        {
            var expected = Fields[index];
            var actual = fields[index];
            if (expected.Name != actual.Name || expected.DataType.Key != actual.DataType.Key || expected.Rank != actual.Rank
                || expected.IsOptional != actual.IsOptional || expected.AllowSubtypes != actual.AllowSubtypes)
            {
                throw new InvalidOperationException("NodeSet Definition and BSD declare different structure fields.");
            }
        }
        for (var index = 0; index < Members.Count; index++)
        {
            if (Members[index].Name != members[index].Name || Members[index].Value != members[index].Value)
            {
                throw new InvalidOperationException("NodeSet Definition and BSD declare different enumeration values.");
            }
        }
    }
}
