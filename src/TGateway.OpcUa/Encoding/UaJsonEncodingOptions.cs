namespace TGateway.OpcUa;

/// <summary>
/// 固定一次写入使用的现代UA JSON规则，预设可共享，自定义值在构造完成后不可变。
/// </summary>
public sealed record UaJsonEncodingOptions
{
    /// <summary>
    /// 省略普通默认字段并保留控制字段，作为未指定选项时的编码合同。
    /// </summary>
    public static UaJsonEncodingOptions Compact { get; } = new();

    /// <summary>
    /// 保留普通默认字段，以名称提示输出枚举和状态，字段存在性表达可选值与Union分支。
    /// </summary>
    public static UaJsonEncodingOptions Verbose { get; } = new()
    {
        IgnoreNullValues = false,
        IgnoreDefaultValues = false,
        EnumerationAsNumber = false,
        IgnoreUnionSwitchField = true,
        IgnoreOptionalFieldEncodingMask = true,
        OmitStatusCodeSymbol = false
    };

    /// <summary>
    /// 已知具体类型的正文省略类型制品，抽象Variant和ExtensionObject仍保留各自身份。
    /// </summary>
    public static UaJsonEncodingOptions RawData { get; } = Verbose with { SuppressArtifacts = true };

    /// <summary>
    /// 缩进也计入最终消息字节配额，不改变字段和值的协议含义。
    /// </summary>
    public bool Indented { get; init; }

    /// <summary>
    /// 普通空引用字段可省略，显式存在的可选字段和选中Union分支始终保留。
    /// </summary>
    public bool IgnoreNullValues { get; init; } = true;

    /// <summary>
    /// 普通默认标量可省略，显式空数组和可选字段存在位始终保留。
    /// </summary>
    public bool IgnoreDefaultValues { get; init; } = true;

    /// <summary>
    /// 自描述Variant和DataValue省略可空内置类型的默认Value；数组保留形状，数值零和false仍写出。
    /// 启用时空GUID正文写为null，裸日期正文仍保留时间文本；默认关闭以保留既有输出。
    /// </summary>
    public bool OmitDefaultVariantValues { get; init; }

    /// <summary>
    /// 枚举使用声明宽度的数值，否则写入名称提示和完整数值后缀。
    /// </summary>
    public bool EnumerationAsNumber { get; init; } = true;

    /// <summary>
    /// Union只输出选中的字段；非法选择器即使省略制品仍拒绝。
    /// </summary>
    public bool IgnoreUnionSwitchField { get; init; }

    /// <summary>
    /// 可选字段通过实际字段是否存在表达，不额外输出EncodingMask。
    /// </summary>
    public bool IgnoreOptionalFieldEncodingMask { get; init; }

    /// <summary>
    /// 身份默认绑定URI；关闭时使用当前上下文中的namespace和server索引。
    /// </summary>
    public bool ForceNamespaceUri { get; init; } = true;

    /// <summary>
    /// 仅在明确具体类型或DataValue元数据的边界省略UaTypeId或UaType。
    /// </summary>
    public bool SuppressArtifacts { get; init; }

    /// <summary>
    /// 非Good状态仅输出完整Code，不附带从标准声明生成的Symbol提示。
    /// </summary>
    public bool OmitStatusCodeSymbol { get; init; } = true;
}
