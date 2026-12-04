using System;

namespace TGateway.OpcUa;

/// <summary>
/// 未知运行时结构的 AOT 值容器，分别保存字段值、存在状态与 Union 分支。
/// </summary>
public sealed class UaStructureValue
{
    /// <summary>
    /// 字段值归本容器持有，缺省值不代表字段被省略。
    /// </summary>
    private readonly object?[] _values;

    /// <summary>
    /// 显式存在位可区分缺少字段与存在但值为 null。
    /// </summary>
    private readonly bool[] _present;

    /// <summary>
    /// 绑定不可变描述计划，必填字段初始化为存在状态。
    /// </summary>
    public UaStructureValue(UaTypeDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        if (descriptor.IsAbstract)
            throw new ArgumentException("Abstract complex types cannot be instantiated.", nameof(descriptor));
        if (descriptor.Kind is UaTypeKind.Enumeration or UaTypeKind.ScalarAlias or UaTypeKind.IntegerOptionSet)
            throw new ArgumentException("Scalar values use their declared numeric storage.", nameof(descriptor));
        Descriptor = descriptor;
        _values = new object?[descriptor.Fields.Count];
        _present = new bool[descriptor.Fields.Count];
        for (var index = 0; index < _present.Length; index++)
            _present[index] = descriptor.Kind != UaTypeKind.Union && !descriptor.Fields[index].IsOptional;
    }

    /// <summary>
    /// 值的固定类型计划，不能在填充字段后替换。
    /// </summary>
    public UaTypeDescriptor Descriptor { get; }

    /// <summary>
    /// Union 的一基分支编号，零表示空 Union。
    /// </summary>
    public uint UnionSwitch { get; private set; }

    /// <summary>
    /// 按索引访问字段；先校验索引，再清除 Union 旧分支的强引用。
    /// </summary>
    public object? this[int index]
    {
        get => _values[index];
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(index);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, _values.Length);
            if (Descriptor.Kind == UaTypeKind.Union)
            {
                Array.Clear(_values);
                Array.Clear(_present);
                UnionSwitch = checked((uint)index + 1);
            }
            _values[index] = value;
            _present[index] = true;
        }
    }

    /// <summary>
    /// 通过描述器名称索引访问字段，不使用反射。
    /// </summary>
    public object? this[string name]
    {
        get => this[Descriptor.GetFieldIndex(name)];
        set => this[Descriptor.GetFieldIndex(name)] = value;
    }

    /// <summary>
    /// 查询字段是否参与编码，显式 null 仍可返回存在。
    /// </summary>
    public bool IsPresent(int index) => _present[index];

    /// <summary>
    /// 省略可选字段或清空选中的 Union 分支；必填字段不可省略。
    /// </summary>
    public void Unset(string name)
    {
        var index = Descriptor.GetFieldIndex(name);
        if (Descriptor.Kind != UaTypeKind.Union && !Descriptor.Fields[index].IsOptional)
            throw new InvalidOperationException("Required complex type field cannot be omitted.");
        _values[index] = null;
        _present[index] = false;
        if (Descriptor.Kind == UaTypeKind.Union && UnionSwitch == index + 1)
            UnionSwitch = 0;
    }
}
