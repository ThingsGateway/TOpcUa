using System;

namespace TGateway.OpcUa;

/// <summary>
/// 以托管引用和完整数值位承载内置值；标量工厂与静态访问器由源生成提供，矩阵单独保留维度。
/// </summary>
public readonly partial record struct UaVariant
{
    /// <summary>
    /// 普通引用的元数据位与低八位类型编号分离，不与内联数值共用解释方式。
    /// </summary>
    private const ulong ArrayFlag = 1UL << 8;

    /// <summary>紧凑本地化标量直接保存正文，语言编号与类型、存在状态共用元数据位。</summary>
    private const ulong TextOnlyLocalizedTextFlag = 1UL << 9;

    /// <summary>低十位保留类型和形态，稳定语言编号只使用引用值的高位。</summary>
    private const int LocalizedTextLocaleShift = 10;

    /// <summary>
    /// 空 Variant 的存在标记只由 DataValue 使用，不为每个显式空值分配对象。
    /// </summary>
    private static readonly UaVariantScalarTag NullTag = new(UaBuiltInType.Null);

    /// <summary>
    /// 普通值直接保留调用方引用；内联标量使用共享类型标记，矩阵引用值和维度载体。
    /// </summary>
    private readonly object? _storage;

    /// <summary>
    /// 标量保存完整六十四位；普通引用保存类型与数组标记，二者通过托管标记区分。
    /// </summary>
    private readonly ulong _bits;

    /// <summary>
    /// 保留通用构造入口和原始对象身份；类型与存储是否匹配仍由业务校验及编码边界判断。
    /// </summary>
    public UaVariant(UaBuiltInType Type, object? Value, bool IsArray = false, int[]? Dimensions = null)
    {
        _storage = Dimensions == null ? Value : new UaVariantDimensions(Value, Dimensions);
        _bits = (byte)Type | (IsArray ? ArrayFlag : 0);
    }

    /// <summary>
    /// 源生成工厂使用已知静态标记保存原始数值位，构造时不经过 object 装箱。
    /// </summary>
    private UaVariant(UaVariantScalarTag tag, ulong bits)
    {
        _storage = tag;
        _bits = bits;
    }

    /// <summary>编译期已知的文本标量共享普通引用布局，额外元数据只占尚未使用的标记位。</summary>
    private UaVariant(string? text, ulong metadata)
    {
        _storage = text;
        _bits = metadata;
    }

    /// <summary>
    /// 类型标记不占用数值有效位，完整 UInt64 和浮点特殊值因此都可保留。
    /// </summary>
    public UaBuiltInType Type
    {
        get => _storage is UaVariantScalarTag tag ? tag.Type : (UaBuiltInType)(byte)_bits;
        init => this = new UaVariant(value, Value, IsArray, Dimensions);
    }

    /// <summary>
    /// 提供通用对象访问；内联标量在调用方选择此入口时才装箱，编解码使用生成的静态访问器。
    /// </summary>
    public object? Value
    {
        get => _storage is UaVariantScalarTag ? BoxScalar() : HasCompactLocalizedText ? GetLocalizedText()
            : _storage is UaVariantDimensions matrix ? matrix.Value : _storage;
        init => this = new UaVariant(Type, value, IsArray, Dimensions);
    }

    /// <summary>
    /// 数组标记与实际 CLR 存储分开保留，错误输入不会在构造时被隐式转换为合法值。
    /// </summary>
    public bool IsArray
    {
        get => _storage is not UaVariantScalarTag && (_bits & ArrayFlag) != 0;
        init => this = new UaVariant(Type, Value, value, Dimensions);
    }

    /// <summary>
    /// 只有矩阵持有维度载体，维度数组身份及调用方原有所有权保持不变。
    /// </summary>
    public int[]? Dimensions
    {
        get => (_storage as UaVariantDimensions)?.Dimensions;
        init => this = new UaVariant(Type, Value, IsArray, value);
    }

    /// <summary>
    /// 静态工厂产生的标量存储已经与类型对应，业务验证可以跳过 object 物化。
    /// </summary>
    internal bool HasInlineScalar => _storage is UaVariantScalarTag;

    /// <summary>紧凑文本标志只适用于普通引用，数值内联的同一位仍属于原始数值。</summary>
    internal bool HasCompactLocalizedText => _storage is not UaVariantScalarTag && (_bits & TextOnlyLocalizedTextFlag) != 0;

    /// <summary>
    /// 默认位模式为缺失数据值保留，类型不为空的 null 引用仍然属于存在的 Variant。
    /// </summary>
    internal bool HasStoredValue => _storage != null || _bits != 0;

    /// <summary>
    /// 给存在的空 Variant 添加共享标记，不改变其对外值、类型和相等性。
    /// </summary>
    internal UaVariant WithPresence() => HasStoredValue ? this : new UaVariant(NullTag, 0);

    /// <summary>
    /// 保持原有位置解构入口，引用数组和维度不会在解构时复制。
    /// </summary>
    public void Deconstruct(out UaBuiltInType Type, out object? Value, out bool IsArray, out int[]? Dimensions)
    {
        Type = this.Type;
        Value = this.Value;
        IsArray = this.IsArray;
        Dimensions = this.Dimensions;
    }

    /// <summary>
    /// 数值按 CLR 值相等性比较，浮点负零和 NaN 保持既有语义；数组及维度仍按引用比较。
    /// </summary>
    public bool Equals(UaVariant other)
    {
        if (Type != other.Type || IsArray != other.IsArray || !ReferenceEquals(Dimensions, other.Dimensions))
        {
            return false;
        }

        if (ReferenceEquals(_storage, other._storage) && _bits == other._bits)
        {
            return true;
        }

        return HasInlineScalar && other.HasInlineScalar ? ScalarEquals(other) : Equals(Value, other.Value);
    }

    /// <summary>
    /// 相等的对象表示和内联表示使用相同哈希，显式空 Variant 与默认 Variant 也保持一致。
    /// </summary>
    public override int GetHashCode() => HasInlineScalar ? ScalarHashCode() : HasCompactLocalizedText
        ? HashCode.Combine(Type, GetLocalizedText(), IsArray, Dimensions) : HashCode.Combine(Type, Value, IsArray, Dimensions);
}

/// <summary>
/// 进程内共享的标量类型标签，不包含每个业务值的数值数据。
/// </summary>
internal sealed record UaVariantScalarTag(UaBuiltInType Type);

/// <summary>
/// 矩阵保留原始值和维度引用，普通标量及一维数组无需此载体。
/// </summary>
internal sealed record UaVariantDimensions(object? Value, int[] Dimensions);
