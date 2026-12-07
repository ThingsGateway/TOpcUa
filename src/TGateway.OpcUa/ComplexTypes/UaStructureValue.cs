using System;

namespace TGateway.OpcUa;

/// <summary>
/// 未知运行时结构的 AOT 值容器，分别保存字段值、存在状态与 Union 分支。
/// </summary>
public sealed class UaStructureValue
{
    /// <summary>
    /// 普通结构保留有类型的字段数组，Union 用 null 标识单分支存储。
    /// </summary>
    private readonly object?[]? _values;

    /// <summary>
    /// 普通结构持有 bool[] 存在位，Union 持有当前分支值；固定存储形态由构造函数确定。
    /// </summary>
    private object? _state;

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
        if (descriptor.Kind == UaTypeKind.Union)
            return;
        _values = new object?[descriptor.Fields.Count];
        var present = new bool[_values.Length];
        _state = present;
        for (var index = 0; index < present.Length; index++)
            present[index] = !descriptor.Fields[index].IsOptional;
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
    /// 普通结构直接访问字段数组；Union 只替换当前值，非法索引保留当前分支。
    /// </summary>
    public object? this[int index]
    {
        get
        {
            if (_values is { } values) return values[index];
            if ((uint)index >= (uint)Descriptor.Fields.Count) throw new IndexOutOfRangeException();
            return UnionSwitch == (uint)index + 1 ? _state : null;
        }
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(index);
            if (_values is { } values)
            {
                ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, values.Length);
                values[index] = value;
                ((bool[])_state!)[index] = true;
                return;
            }
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, Descriptor.Fields.Count);
            _state = value;
            UnionSwitch = checked((uint)index + 1);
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
    public bool IsPresent(int index)
    {
        if (_values != null) return ((bool[])_state!)[index];
        if ((uint)index >= (uint)Descriptor.Fields.Count) throw new IndexOutOfRangeException();
        return UnionSwitch == (uint)index + 1;
    }

    /// <summary>
    /// 省略可选字段或清空选中的 Union 分支；必填字段不可省略。
    /// </summary>
    public void Unset(string name)
    {
        var index = Descriptor.GetFieldIndex(name);
        if (_values is { } values)
        {
            if (!Descriptor.Fields[index].IsOptional)
                throw new InvalidOperationException("Required complex type field cannot be omitted.");
            values[index] = null;
            ((bool[])_state!)[index] = false;
            return;
        }
        if (UnionSwitch == (uint)index + 1)
        {
            _state = null;
            UnionSwitch = 0;
        }
    }
}
