using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml;
using System.Xml.Linq;

namespace TOpcUa.Generators;

/// <summary>
/// 编译期解析后的标准声明；不保存语法树或运行时反射对象。
/// </summary>
internal sealed class ProtocolModel
{
    /// <summary>
    /// 内置别名到线类型的映射。
    /// </summary>
    internal Dictionary<string, string> Aliases { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// 按源声明顺序保存的结构。
    /// </summary>
    internal List<ProtocolType> Types { get; } = new();

    /// <summary>
    /// 枚举的存储宽度和声明成员。
    /// </summary>
    internal Dictionary<string, ProtocolEnum> Enums { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// 需要生成调用与服务分派的服务名称。
    /// </summary>
    internal List<string> Services { get; } = new();

    /// <summary>
    /// 标准内置、别名、枚举和结构的数据类型身份，零编号的局部线格式别名不发布节点常量。
    /// </summary>
    internal Dictionary<string, uint> DataTypeIds { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// 标准 NodeSet 中的实际父节点身份，枚举、标量别名和 Decimal 不按 CLR 存储推测父链。
    /// </summary>
    internal Dictionary<uint, uint> ParentDataTypeIds { get; } = new();

    /// <summary>
    /// 仅发布标准 NodeSet 实际包含的类型，服务内部声明不虚构 namespace0 节点。
    /// </summary>
    internal Dictionary<string, ProtocolNode> AddressSpaceTypes { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// 以禁止外部实体的 XML 读取器解析生成输入。
    /// </summary>
    internal static ProtocolModel Parse(string text)
    {
        using var input = new StringReader(text);
        using var reader = XmlReader.Create(input, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null
        });
        var root = XElement.Load(reader);
        if (root.Name != "Protocol")
            throw new InvalidOperationException("Expected Protocol root element.");
        var model = new ProtocolModel();
        foreach (var node in root.Elements())
        {
            var name = Required(node, "Name");
            var identifier = uint.Parse((string?)node.Attribute("DataTypeId") ?? "0", System.Globalization.CultureInfo.InvariantCulture);
            if (identifier != 0) model.DataTypeIds.Add(name, identifier);
            if (node.Attribute("ParentId") is { } parent)
                model.ParentDataTypeIds.Add(identifier, uint.Parse(parent.Value, System.Globalization.CultureInfo.InvariantCulture));
            if ((string?)node.Attribute("InAddressSpace") == "true")
                model.AddressSpaceTypes.Add(name, new ProtocolNode(identifier, (string?)node.Attribute("Abstract") == "true",
                    node.Elements("NodeValue").Select(static value => new ProtocolEnumValue(Required(value, "Name"), Required(value, "Number"))).ToArray()));
            switch (node.Name.LocalName)
            {
                case "Identity":
                    break;
                case "Alias":
                    model.Aliases.Add(name, Required(node, "Type"));
                    break;
                case "Enum":
                    model.Enums.Add(name, new ProtocolEnum(name, Required(node, "Storage"), (string?)node.Attribute("Flags") == "true",
                        node.Elements("Value").Select(static value => new ProtocolEnumValue(Required(value, "Name"), Required(value, "Number"))).ToArray()));
                    break;
                case "Type":
                    model.Types.Add(new ProtocolType(name, (string?)node.Attribute("Base"), Required(node, "Kind"),
                        uint.Parse(Required(node, "DataTypeId"), System.Globalization.CultureInfo.InvariantCulture),
                        uint.Parse(Required(node, "BinaryId"), System.Globalization.CultureInfo.InvariantCulture),
                        node.Elements("Field").Select(static field => new ProtocolField(Required(field, "Name"), Required(field, "Type"),
                            (string?)field.Attribute("Array") == "true", (string?)field.Attribute("Optional") == "true",
                            (string?)field.Attribute("Storage"))).ToArray(),
                        uint.Parse((string?)node.Attribute("XmlId") ?? "0", System.Globalization.CultureInfo.InvariantCulture),
                        bool.Parse((string?)node.Attribute("SequenceEncoding") ?? "false"),
                        bool.Parse((string?)node.Attribute("MetadataText") ?? "false"),
                        bool.Parse((string?)node.Attribute("SequenceDecoding") ?? "false"),
                        bool.Parse((string?)node.Attribute("ValueRecord") ?? "false")));
                    break;
                case "Service":
                    model.Services.Add(name);
                    break;
                default:
                    throw new InvalidOperationException("Unsupported protocol declaration: " + node.Name);
            }
        }
        return model;
    }

    /// <summary>
    /// 读取必填属性；错误输入作为编译诊断报告，不默默生成缺失字段。
    /// </summary>
    private static string Required(XElement element, string name)
    {
        return (string?)element.Attribute(name)
            ?? throw new InvalidOperationException("Missing protocol attribute: " + name);
    }

    /// <summary>
    /// 展开继承字段，检查循环及不存在的基类型。
    /// </summary>
    internal IReadOnlyList<ProtocolField> Fields(ProtocolType type)
    {
        var result = new List<ProtocolField>();
        AddFields(type, result, new HashSet<string>(StringComparer.Ordinal));
        return result;
    }

    /// <summary>
    /// 在编译期完成继承展开，运行时编码器无需查找类型元数据。
    /// </summary>
    private void AddFields(ProtocolType type, List<ProtocolField> result, HashSet<string> path)
    {
        if (!path.Add(type.Name))
            throw new InvalidOperationException("Cyclic protocol inheritance: " + type.Name);
        if (type.BaseName != null)
            AddFields(Types.Single(item => item.Name == type.BaseName), result, path);
        result.AddRange(type.Fields);
        path.Remove(type.Name);
    }
}

/// <summary>
/// namespace0 类型节点的不可变声明，选项集成员使用标准节点定义中的位索引。
/// </summary>
internal sealed class ProtocolNode
{
    /// <summary>
    /// 标准节点身份，不能由编码编号推导。
    /// </summary>
    internal readonly uint DataTypeId;

    /// <summary>
    /// 抽象类型仍发布发现元数据，实例创建规则由服务层控制。
    /// </summary>
    internal readonly bool IsAbstract;

    /// <summary>
    /// 标准 EnumDefinition 的原始成员数值或位索引。
    /// </summary>
    internal readonly ProtocolEnumValue[] Values;

    /// <summary>
    /// 冻结类型节点元数据，不借用 XML 元素或运行时模型对象。
    /// </summary>
    internal ProtocolNode(uint dataTypeId, bool isAbstract, ProtocolEnumValue[] values)
    {
        DataTypeId = dataTypeId;
        IsAbstract = isAbstract;
        Values = values;
    }
}

/// <summary>
/// 一个结构或服务消息的纯数据声明。
/// </summary>
internal sealed class ProtocolType
{
    /// <summary>
    /// 生成类型名及消息种类。
    /// </summary>
    internal readonly string Name, Kind;

    /// <summary>
    /// 继承关系在编译期展开。
    /// </summary>
    internal readonly string? BaseName;

    /// <summary>
    /// 数据类型节点编号，与其二进制编码节点分别保存。
    /// </summary>
    internal readonly uint DataTypeId;

    /// <summary>
    /// 标准 BinaryEncoding 节点编号。
    /// </summary>
    internal readonly uint BinaryId;

    /// <summary>
    /// XML 扩展对象使用独立编码节点，不能通过 Binary 节点加减数值推测。
    /// </summary>
    internal readonly uint XmlId;

    /// <summary>
    /// 数组正文或服务响应可按声明顺序同步编码逐项来源，标量仍使用同一字段编码规则。
    /// </summary>
    internal readonly bool SequenceEncoding;

    /// <summary>端点说明中的字符串可由客户端有界复用，普通业务模型不启用此读取入口。</summary>
    internal readonly bool MetadataText;

    /// <summary>按线顺序逐项消费数组字段，结构行复用有界字段缓冲或直接交付标量，完整模型仍保留独占数组。</summary>
    internal readonly bool SequenceDecoding;

    /// <summary>没有协议继承链的行记录可按值内联到页数组，避免逐项创建 CLR 对象。</summary>
    internal readonly bool ValueRecord;

    /// <summary>
    /// 仅包含当前类型直接声明的字段。
    /// </summary>
    internal readonly ProtocolField[] Fields;

    /// <summary>
    /// 保存不可变生成输入。
    /// </summary>
    internal ProtocolType(string name, string? baseName, string kind, uint dataTypeId, uint binaryId, ProtocolField[] fields, uint xmlId = 0,
        bool sequenceEncoding = false, bool metadataText = false, bool sequenceDecoding = false, bool valueRecord = false)
    {
        Name = name;
        BaseName = baseName;
        Kind = kind;
        DataTypeId = dataTypeId;
        BinaryId = binaryId;
        XmlId = xmlId;
        SequenceEncoding = sequenceEncoding;
        MetadataText = metadataText;
        SequenceDecoding = sequenceDecoding;
        ValueRecord = valueRecord;
        Fields = fields;
    }
}

/// <summary>
/// 按线格式顺序排列的字段声明。
/// </summary>
internal sealed class ProtocolField
{
    /// <summary>
    /// 字段名称及未展开的声明类型。
    /// </summary>
    internal readonly string Name, Type;

    /// <summary>
    /// 是否带 Int32 长度前缀的一维数组。
    /// </summary>
    internal readonly bool IsArray;

    /// <summary>
    /// 可选字段在全部继承字段中的可选顺序决定 UInt32 掩码位，独立于 null 或默认值。
    /// </summary>
    internal readonly bool IsOptional;

    /// <summary>按字段选择已实现的完整结果页载体，元素类型和字段顺序仍由原协议声明决定。</summary>
    internal readonly string? Storage;

    /// <summary>公开字段以页对象交付时，XML 编码器按列表索引读取。</summary>
    internal bool UsesPublicPage => Storage is "UaHistoryValues" or "UaHistoryModifications" or "UaEventFields";

    /// <summary>
    /// 保存字段的标准声明。
    /// </summary>
    internal ProtocolField(string name, string type, bool isArray, bool isOptional = false, string? storage = null)
    {
        Name = name;
        Type = type;
        IsArray = isArray;
        IsOptional = isOptional;
        Storage = storage;
    }
}

/// <summary>
/// 生成枚举及其线存储宽度。
/// </summary>
internal sealed class ProtocolEnum
{
    /// <summary>
    /// 枚举名称和内置数值存储类型。
    /// </summary>
    internal readonly string Name, Storage;

    /// <summary>
    /// 是否按位组合。
    /// </summary>
    internal readonly bool Flags;

    /// <summary>
    /// 标准数值成员，未知线上数值仍由 CLR 枚举保留。
    /// </summary>
    internal readonly ProtocolEnumValue[] Values;

    /// <summary>
    /// 保存枚举声明。
    /// </summary>
    internal ProtocolEnum(string name, string storage, bool flags, ProtocolEnumValue[] values)
    {
        Name = name;
        Storage = storage;
        Flags = flags;
        Values = values;
    }
}

/// <summary>
/// 枚举成员的名称及规范数值。
/// </summary>
internal sealed class ProtocolEnumValue
{
    /// <summary>
    /// 标准成员名与十进制数值。
    /// </summary>
    internal readonly string Name, Number;

    /// <summary>
    /// 保存枚举成员，不在生成期间改变其数值。
    /// </summary>
    internal ProtocolEnumValue(string name, string number)
    {
        Name = name;
        Number = number;
    }
}
