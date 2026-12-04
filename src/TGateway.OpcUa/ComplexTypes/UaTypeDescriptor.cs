using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Text.Json.Serialization;

namespace TGateway.OpcUa;

/// <summary>
/// 复杂类型的线格式种类，运行时描述器可以在 NativeAOT 中直接执行。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<UaTypeKind>))]
public enum UaTypeKind
{
    /// <summary>
    /// 按声明顺序编码全部字段。
    /// </summary>
    Structure,

    /// <summary>
    /// 在字段前编码 UInt32 可选字段存在掩码。
    /// </summary>
    OptionalStructure,

    /// <summary>
    /// 编码分支号及至多一个字段，零分支没有正文。
    /// </summary>
    Union,

    /// <summary>
    /// 使用整数线值，并保留尚未命名的枚举数值。
    /// </summary>
    Enumeration,

    /// <summary>
    /// 自定义类型沿用基础内置类型的编码。
    /// </summary>
    ScalarAlias,

    /// <summary>
    /// 继承标准 OptionSet 的结构，按顺序编码 Value 与 ValidBits 两个字节串，成员元数据为位索引。
    /// </summary>
    OptionSet,

    /// <summary>
    /// 使用 Byte、UInt16、UInt32 或 UInt64 基础存储的位集合，成员元数据保留位索引。
    /// </summary>
    IntegerOptionSet
}

/// <summary>
/// 结构字段的固定编码合同；允许子类型时通过 ExtensionObject 保存实际编码身份。
/// </summary>
public sealed record UaFieldDescriptor(string Name, UaNodeId DataTypeId, bool IsArray = false,
    bool IsOptional = false, bool AllowSubtypes = false, int ArrayRank = 1, string? XmlNamespaceUri = null);

/// <summary>
/// 枚举的显示元数据，成员名称不影响线上的数值编码。
/// </summary>
public sealed record UaEnumMember(string Name, long Value, UaLocalizedText DisplayName = default,
    UaLocalizedText Description = default);

/// <summary>
/// 固定结构字段、存在位与名称索引，避免运行时反射和重复解析。
/// </summary>
public sealed class UaTypeDescriptor
{
    /// <summary>
    /// 字段名称采用区分大小写的协议比较规则。
    /// </summary>
    private readonly Dictionary<string, int> _fieldIndexes = new(StringComparer.Ordinal);

    /// <summary>
    /// 复制并验证模型定义；外部集合后续修改不影响已发布计划。
    /// </summary>
    public UaTypeDescriptor(UaNodeId dataTypeId, UaNodeId binaryEncodingId, string name, UaTypeKind kind,
        IEnumerable<UaFieldDescriptor>? fields = null, UaBuiltInType enumStorage = UaBuiltInType.Int32,
        IEnumerable<UaEnumMember>? enumMembers = null, string namespaceUri = "", UaNodeId xmlEncodingId = default,
        string? xmlNamespaceUri = null, UaNodeId baseDataTypeId = default, int inheritedFieldCount = 0,
        bool isAbstract = false)
    {
        if (dataTypeId.IsNull)
            throw new ArgumentException("Complex data type requires a non-null identifier.", nameof(dataTypeId));
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(namespaceUri);
        if (!xmlEncodingId.IsNull && (xmlEncodingId == dataTypeId || xmlEncodingId == binaryEncodingId))
            throw new ArgumentException("XML encoding identity must differ from the data type and Binary encoding.", nameof(xmlEncodingId));
        if (baseDataTypeId == dataTypeId || inheritedFieldCount < 0 || baseDataTypeId.IsNull && inheritedFieldCount != 0)
            throw new ArgumentException("Invalid complex type inheritance identity or field count.", nameof(baseDataTypeId));
        if ((uint)kind > (uint)UaTypeKind.IntegerOptionSet)
            throw new ArgumentOutOfRangeException(nameof(kind));
        if (kind == UaTypeKind.Enumeration && enumStorage is not (UaBuiltInType.SByte or UaBuiltInType.Byte
            or UaBuiltInType.Int16 or UaBuiltInType.UInt16 or UaBuiltInType.Int32 or UaBuiltInType.UInt32
            or UaBuiltInType.Int64 or UaBuiltInType.UInt64))
            throw new ArgumentException("Invalid enumeration storage type.", nameof(enumStorage));
        if (kind == UaTypeKind.ScalarAlias && (enumStorage == UaBuiltInType.Null || (byte)enumStorage > 25))
            throw new ArgumentException("Invalid scalar alias storage type.", nameof(enumStorage));
        if (kind == UaTypeKind.IntegerOptionSet && enumStorage is not (UaBuiltInType.Byte or UaBuiltInType.UInt16 or UaBuiltInType.UInt32 or UaBuiltInType.UInt64))
            throw new ArgumentException("Integer OptionSet requires unsigned integer storage.", nameof(enumStorage));

        var copy = new List<UaFieldDescriptor>();
        var optional = 0;
        foreach (var field in fields ?? Array.Empty<UaFieldDescriptor>())
        {
            ArgumentNullException.ThrowIfNull(field);
            if (copy.Count >= 10000 || string.IsNullOrEmpty(field.Name)
                || !_fieldIndexes.TryAdd(field.Name, copy.Count) || field.DataTypeId.IsNull
                || field.ArrayRank < 1 || field.ArrayRank > 32)
                throw new ArgumentException("Invalid complex type field count, name or data type.", nameof(fields));
            if (field.IsOptional)
                optional++;
            copy.Add(field);
        }
        if (optional > 32 || kind != UaTypeKind.OptionalStructure && optional != 0
            || kind is UaTypeKind.Enumeration or UaTypeKind.ScalarAlias or UaTypeKind.IntegerOptionSet && copy.Count != 0)
            throw new ArgumentException("Invalid complex type optional mask or fields.", nameof(fields));
        if (inheritedFieldCount > copy.Count)
            throw new ArgumentOutOfRangeException(nameof(inheritedFieldCount));
        if (kind == UaTypeKind.OptionSet && (copy.Count != 2 || copy[0].Name != "Value" || copy[1].Name != "ValidBits"
            || copy.Exists(field => field.DataTypeId != UaNodeIds.ByteString || field.IsArray || field.IsOptional || field.AllowSubtypes)))
            throw new ArgumentException("Structure OptionSet requires Value and ValidBits scalar ByteString fields.", nameof(fields));

        DataTypeId = dataTypeId;
        BinaryEncodingId = binaryEncodingId;
        Name = name;
        Kind = kind;
        EnumStorage = enumStorage;
        NamespaceUri = namespaceUri;
        XmlEncodingId = xmlEncodingId;
        XmlNamespaceUri = xmlNamespaceUri ?? namespaceUri;
        BaseDataTypeId = baseDataTypeId;
        InheritedFieldCount = inheritedFieldCount;
        IsAbstract = isAbstract;
        Fields = copy.AsReadOnly();
        EnumMembers = new List<UaEnumMember>(enumMembers ?? Array.Empty<UaEnumMember>()).AsReadOnly();
        HasValidXmlNames = IsValidXmlName(name);
        foreach (var field in copy)
            HasValidXmlNames &= IsValidXmlName(field.Name)
                && !(kind == UaTypeKind.OptionalStructure && field.Name == "EncodingMask"
                    || kind == UaTypeKind.Union && field.Name == "SwitchField");
        if (kind is UaTypeKind.OptionSet or UaTypeKind.IntegerOptionSet)
        {
            var bitIndexes = new HashSet<long>();
            var memberNames = new HashSet<string>(StringComparer.Ordinal);
            var width = kind == UaTypeKind.OptionSet ? (long)int.MaxValue + 1 : enumStorage switch
            {
                UaBuiltInType.Byte => sizeof(byte) * 8,
                UaBuiltInType.UInt16 => sizeof(ushort) * 8,
                UaBuiltInType.UInt32 => sizeof(uint) * 8,
                _ => sizeof(ulong) * 8
            };
            foreach (var member in EnumMembers)
            {
                if (member == null || string.IsNullOrEmpty(member.Name) || member.Value < 0 || member.Value >= width
                    || !bitIndexes.Add(member.Value) || !memberNames.Add(member.Name))
                    throw new ArgumentException("Invalid OptionSet bit index or duplicate member identity.", nameof(enumMembers));
            }
        }
    }

    /// <summary>
    /// 当前会话内的数据类型节点标识。
    /// </summary>
    public UaNodeId DataTypeId { get; }

    /// <summary>
    /// 默认二进制编码节点，与数据类型标识分别保存。
    /// </summary>
    public UaNodeId BinaryEncodingId { get; }

    /// <summary>
    /// 显式 Default XML 编码节点，不根据二进制或类型编号推算。
    /// </summary>
    public UaNodeId XmlEncodingId { get; }

    /// <summary>
    /// XML 类型根与字段使用的展开命名空间，允许与数据类型的节点 URI 分别声明。
    /// </summary>
    public string XmlNamespaceUri { get; }

    /// <summary>
    /// 声明的直接父类型身份；保留继承关系以便导出后重建各层 XML 字段命名空间。
    /// </summary>
    public UaNodeId BaseDataTypeId { get; }

    /// <summary>
    /// 展平字段列表中来自父结构的前缀长度，Binary 编解码仍直接使用完整列表。
    /// </summary>
    public int InheritedFieldCount { get; }

    /// <summary>
    /// 抽象计划仅提供继承和子类型元数据，不能作为具体 ExtensionObject 实例编码。
    /// </summary>
    public bool IsAbstract { get; }

    /// <summary>
    /// XML 名称在冷路径一次校验，嵌套结构与高频转换不重复扫描全部字段名。
    /// </summary>
    internal bool HasValidXmlNames { get; }

    /// <summary>
    /// 模型中声明的类型名称。
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// 字段计划采用的线格式。
    /// </summary>
    public UaTypeKind Kind { get; }

    /// <summary>
    /// 按继承后的实际编码顺序发布的只读字段。
    /// </summary>
    public ReadOnlyCollection<UaFieldDescriptor> Fields { get; }

    /// <summary>
    /// 枚举、整数位集合或标量别名的内置存储类型；结构位集合仍由其两个字节串字段编码。
    /// </summary>
    public UaBuiltInType EnumStorage { get; }

    /// <summary>
    /// 可用于展示与模型导出的枚举成员。
    /// </summary>
    public ReadOnlyCollection<UaEnumMember> EnumMembers { get; }

    /// <summary>
    /// 数据类型所在的命名空间 URI，不以会话索引作为跨会话身份。
    /// </summary>
    public string NamespaceUri { get; }

    /// <summary>
    /// 返回预建字段索引；未知名称明确失败。
    /// </summary>
    public int GetFieldIndex(string name)
    {
        return _fieldIndexes.TryGetValue(name, out var index) ? index
            : throw new KeyNotFoundException("Complex type does not contain field: " + name);
    }

    /// <summary>
    /// 解码未知字段时使用预建索引，不通过异常或逐字段线性扫描识别名称。
    /// </summary>
    internal bool TryGetFieldIndex(string name, out int index) => _fieldIndexes.TryGetValue(name, out index);

    /// <summary>
    /// 目录发布和导出共用父链校验，防止字段前缀、XML 声明层或缺失父类型被静默改写。
    /// </summary>
    internal void ValidateInheritance(IReadOnlyDictionary<UaNodeId, UaTypeDescriptor> types)
    {
        var current = this;
        var depth = 0;
        while (!current.BaseDataTypeId.IsNull && current.BaseDataTypeId.NamespaceIndex != 0)
        {
            if (++depth > 100 || !types.TryGetValue(current.BaseDataTypeId, out var parent))
                throw new UaException(UaStatusCodes.BadTypeMismatch, "Complex type base is missing, cyclic, or too deep.");
            var inherited = parent.Kind is UaTypeKind.Structure or UaTypeKind.OptionalStructure ? parent.Fields.Count : 0;
            if (current.InheritedFieldCount != inherited || current.Fields.Count < inherited)
                throw new UaException(UaStatusCodes.BadTypeMismatch, "Complex type inherited field count does not match its base.");
            for (var index = 0; index < inherited; index++)
            {
                var actual = current.Fields[index];
                var expected = parent.Fields[index];
                if (actual.Name != expected.Name || actual.DataTypeId != expected.DataTypeId || actual.IsArray != expected.IsArray
                    || actual.ArrayRank != expected.ArrayRank || actual.IsOptional != expected.IsOptional
                    || actual.AllowSubtypes != expected.AllowSubtypes
                    || (actual.XmlNamespaceUri ?? current.XmlNamespaceUri) != (expected.XmlNamespaceUri ?? parent.XmlNamespaceUri))
                    throw new UaException(UaStatusCodes.BadTypeMismatch, "Complex type inherited field contract differs from its base.");
            }
            current = parent;
        }
        if (current.InheritedFieldCount != 0)
            throw new UaException(UaStatusCodes.BadTypeMismatch, "A standard or unspecified base cannot supply custom inherited fields.");
    }

    /// <summary>
    /// Binary 模型可保留非 XML 名称，只有 XML 使用入口才按预检结果明确拒绝。
    /// </summary>
    private static bool IsValidXmlName(string name)
    {
        try { System.Xml.XmlConvert.VerifyNCName(name); return true; }
        catch (System.Xml.XmlException) { return false; }
    }
}
