using System;

namespace TGateway.OpcUa;

/// <summary>
/// 将 C# 类或枚举作为构建期模型声明；运行时使用生成的绑定和值类型，不扫描这些声明。
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Enum, AllowMultiple = false, Inherited = false)]
public sealed class UaDataTypeAttribute : Attribute
{
    /// <summary>
    /// 固定模型 URI 与不带 ns 前缀的本地身份；实际 namespace 索引在生成绑定中按 URI 查找。
    /// </summary>
    public UaDataTypeAttribute(string namespaceUri, string dataTypeId)
    {
        NamespaceUri = namespaceUri;
        DataTypeId = dataTypeId;
    }

    /// <summary>
    /// 数据类型所属的非标准绝对 URI。
    /// </summary>
    public string NamespaceUri { get; }

    /// <summary>
    /// 以 i、s、g 或 b 表示的本地 NodeId，不包含会话 namespace 索引；非标准 URI 中的零或空标识仍然有效。
    /// </summary>
    public string DataTypeId { get; }

    /// <summary>
    /// 结构的本地 Default Binary 编码身份；具体结构必须显式声明，枚举和别名无需提供。
    /// </summary>
    public string? BinaryEncodingId { get; set; }

    /// <summary>
    /// 结构的本地 Default XML 编码身份；未声明时仍可直接编码正文，但不能伪造扩展对象身份。
    /// </summary>
    public string? XmlEncodingId { get; set; }

    /// <summary>
    /// XML 根与字段的展开命名空间，缺省沿用模型 URI。
    /// </summary>
    public string? XmlNamespaceUri { get; set; }

    /// <summary>
    /// 协议类型名，缺省使用 C# 声明名称；不同 URI 的同名类型应分配到不同绑定类。
    /// </summary>
    public string? Name { get; set; }

    /// <summary>
    /// 将相关声明归入同一生成绑定类，不依赖源文件或声明的排列顺序。
    /// </summary>
    public string ModelName { get; set; } = "UaGeneratedModel";

    /// <summary>
    /// 生成绑定类的 CLR 命名空间，缺省使用声明所在命名空间。
    /// </summary>
    public string? ModelNamespace { get; set; }

    /// <summary>
    /// 显式线布局种类；未赋值时类按字段推导结构或可选结构，枚举为普通枚举。
    /// </summary>
    public UaTypeKind Kind { get; set; }

    /// <summary>
    /// 标量别名的内置 CLR 存储类型，仅用于 ScalarAlias 声明。
    /// </summary>
    public Type? StorageType { get; set; }

    /// <summary>
    /// 引用只存在于 NodeSet/BSD 输入中的父类型；不能同时声明 C# 自定义父类。
    /// </summary>
    public string? BaseDataTypeId { get; set; }

    /// <summary>
    /// 显式父类型所属 URI，缺省使用当前类型 URI。
    /// </summary>
    public string? BaseNamespaceUri { get; set; }

    /// <summary>为应用原始class生成节点值绑定，直接读取已声明成员；未启用时仍仅生成独立协议值。</summary>
    public bool GenerateClassBinding { get; set; }

    /// <summary>原始Union类的UInt32选择器成员名，零为空分支；不作为额外线字段。</summary>
    public string? UnionSelectorMember { get; set; }
}
