using System;

namespace TGateway.OpcUa;

/// <summary>
/// 指定一个声明字段的线顺序和可选合同；公共实例数据成员必须逐项标注，不能隐式遗漏。
/// </summary>
[AttributeUsage(AttributeTargets.Field | AttributeTargets.Property, AllowMultiple = false, Inherited = false)]
public sealed class UaFieldAttribute : Attribute
{
    /// <summary>
    /// 顺序从当前声明的零开始连续编号，继承字段由模型图排在本层字段之前。
    /// </summary>
    public UaFieldAttribute(int order)
    {
        Order = order;
    }

    /// <summary>
    /// 当前声明内的固定线顺序，同时决定 Union 的一基选择器顺序。
    /// </summary>
    public int Order { get; }

    /// <summary>
    /// 协议字段名，缺省使用 C# 数据成员名称。
    /// </summary>
    public string? Name { get; set; }

    /// <summary>
    /// 字段是否占用 UInt32 存在掩码中的一位；null 与缺失仍是不同状态。
    /// </summary>
    public bool IsOptional { get; set; }

    /// <summary>
    /// 允许实际派生编码，以 ExtensionObject 保存具体类型身份。
    /// </summary>
    public bool AllowSubtypes { get; set; }

    /// <summary>
    /// 显式数据类型，供 UaMatrix 元素或允许子类型的 ExtensionObject 声明使用。
    /// </summary>
    public Type? DataType { get; set; }

    /// <summary>
    /// 区分相同 CLR 存储的协议类型，例如 UInt32 与 StatusCode、String 与 XmlElement。
    /// </summary>
    public UaBuiltInType BuiltInType { get; set; }

    /// <summary>
    /// 固定标量或数组秩，缺省从声明类型推导；UaMatrix 必须显式指定正秩。
    /// </summary>
    public int ValueRank { get; set; } = UaValueRanks.Scalar;

    /// <summary>
    /// 显式引用 NodeSet/BSD 数据类型身份；结构声明可用 UaStructureValue 或 UaExtensionObject 作为占位类型。
    /// </summary>
    public string? DataTypeId { get; set; }

    /// <summary>
    /// 显式字段身份的 URI，缺省使用声明所在数据类型的 URI。
    /// </summary>
    public string? NamespaceUri { get; set; }

    /// <summary>原始class的Boolean存在成员名，用于区分可选字段缺失与存在的null；不增加线字段。</summary>
    public string? PresenceMember { get; set; }
}
