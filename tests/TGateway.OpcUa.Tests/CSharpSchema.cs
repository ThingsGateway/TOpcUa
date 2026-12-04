using System.Text.Json.Serialization;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 本文件只声明协议模型，测试实际执行独立生成的 CSharpModel 值和 codec，不执行这些声明对象。
/// </summary>
internal static class CSharpSchema
{
    /// <summary>
    /// 主模型 URI 与线上 namespace 索引独立。
    /// </summary>
    internal const string NamespaceUri = "urn:test:csharp:main";

    /// <summary>
    /// 外部模型故意使用不同生成类，用于验证跨 URI 引用。
    /// </summary>
    internal const string ExternalUri = "urn:test:csharp:external";

    /// <summary>
    /// 所有业务生成类型都置于既有模型命名空间。
    /// </summary>
    internal const string ModelNamespace = "TGateway.OpcUa.Models";

    /// <summary>
    /// 主模型绑定类名由编译期常量提供。
    /// </summary>
    internal const string ModelName = "CSharpModel";

    /// <summary>
    /// 抽象父声明只提供共享线字段，不需要具体编码对象。
    /// </summary>
    [UaDataType(NamespaceUri, "s=CSharp.Base", ModelNamespace = ModelNamespace, ModelName = ModelName)]
    internal abstract class Base
    {
        /// <summary>
        /// 父字段在派生结构中排在本层字段之前。
        /// </summary>
        [UaField(0)]
        public ulong Sequence { get; set; }
    }

    /// <summary>
    /// 八位枚举保留完整 signed 存储与同值别名元数据。
    /// </summary>
    [UaDataType(NamespaceUri, "s=CSharp.Tiny", ModelNamespace = ModelNamespace, ModelName = ModelName)]
    [JsonConverter(typeof(JsonStringEnumConverter<Tiny>))]
    internal enum Tiny : sbyte
    {
        /// <summary>
        /// 数值下界独立于显示文本。
        /// </summary>
        [UaEnumValue(DisplayName = "最低", DisplayLocale = "zh-CN", Description = "", DescriptionLocale = "")]
        Minimum = sbyte.MinValue,

        /// <summary>
        /// 别名不合并为前一个成员。
        /// </summary>
        [UaEnumValue(DisplayName = "", DescriptionLocale = "en")]
        Alias = sbyte.MinValue
    }

    /// <summary>
    /// 十六位普通枚举不退化成 Int32。
    /// </summary>
    [UaDataType(NamespaceUri, "s=CSharp.Short", ModelNamespace = ModelNamespace, ModelName = ModelName)]
    [JsonConverter(typeof(JsonStringEnumConverter<Short>))]
    internal enum Short : short
    {
        /// <summary>
        /// 代表完整 signed 下界。
        /// </summary>
        Minimum = short.MinValue
    }

    /// <summary>
    /// 三十二位枚举与标准枚举的线存储一致。
    /// </summary>
    [UaDataType(NamespaceUri, "s=CSharp.State", ModelNamespace = ModelNamespace, ModelName = ModelName)]
    [JsonConverter(typeof(JsonStringEnumConverter<State>))]
    internal enum State
    {
        /// <summary>
        /// 代表完整 signed 下界。
        /// </summary>
        Minimum = int.MinValue
    }

    /// <summary>
    /// 六十四位普通枚举的元数据通过 EnumField 而非 Int32 Definition 承载。
    /// </summary>
    [UaDataType(NamespaceUri, "s=CSharp.Wide", ModelNamespace = ModelNamespace, ModelName = ModelName)]
    [JsonConverter(typeof(JsonStringEnumConverter<Wide>))]
    internal enum Wide : long
    {
        /// <summary>
        /// 完整 Int64 下界不能经过浮点或 Int32 转换。
        /// </summary>
        Minimum = long.MinValue,

        /// <summary>
        /// 完整 Int64 上界与下界独立保留。
        /// </summary>
        Maximum = long.MaxValue
    }

    /// <summary>
    /// 外部结构的字段顺序和编码身份在主模型之外声明。
    /// </summary>
    [UaDataType(ExternalUri, "s=CSharp.External", BinaryEncodingId = "s=CSharp.External.Binary", ModelNamespace = ModelNamespace, ModelName = "CSharpExternalModel")]
    internal sealed class External
    {
        /// <summary>
        /// 跨模型直接内联的有符号计数值。
        /// </summary>
        [UaField(0)]
        public int Counter { get; set; }
    }

    /// <summary>
    /// 派生结构同时包含四宽枚举、跨 URI 字段、字节串数组与两个独立存在位。
    /// </summary>
    [UaDataType(NamespaceUri, "s=CSharp.Frame", BinaryEncodingId = "s=CSharp.Frame.Binary", XmlEncodingId = "s=CSharp.Frame.Xml",
        XmlNamespaceUri = "urn:test:csharp:xml", ModelNamespace = ModelNamespace, ModelName = ModelName)]
    internal sealed class Frame : Base
    {
        /// <summary>
        /// 八位枚举允许读写未声明的线上数值。
        /// </summary>
        [UaField(0)]
        public Tiny TinyCode { get; set; }

        /// <summary>
        /// 十六位枚举按原始存储编码。
        /// </summary>
        [UaField(1)]
        public Short ShortCode { get; set; }

        /// <summary>
        /// 普通标准枚举仍使用三十二位。
        /// </summary>
        [UaField(2)]
        public State StateCode { get; set; }

        /// <summary>
        /// 完整宽枚举参与直接 codec。
        /// </summary>
        [UaField(3)]
        public Wide WideCode { get; set; }

        /// <summary>
        /// 具体嵌套字段由外部绑定类提供生成类型。
        /// </summary>
        [UaField(4)]
        public External? Nested { get; set; }

        /// <summary>
        /// 每个 ByteString 的 null 与空分别保留。
        /// </summary>
        [UaField(5)]
        public byte[]?[]? Blobs { get; set; }

        /// <summary>
        /// 可选字符串存在的 null 与字段缺失不同。
        /// </summary>
        [UaField(6, IsOptional = true)]
        public string? Label { get; set; }

        /// <summary>
        /// 可空值声明必须显式指定存在位。
        /// </summary>
        [UaField(7, IsOptional = true)]
        public int? Mode { get; set; }
    }

    /// <summary>
    /// 一基 Union 选择器来自显式的本层字段顺序。
    /// </summary>
    [UaDataType(NamespaceUri, "s=CSharp.Choice", BinaryEncodingId = "s=CSharp.Choice.Binary", Kind = UaTypeKind.Union,
        ModelNamespace = ModelNamespace, ModelName = ModelName)]
    internal sealed class Choice
    {
        /// <summary>
        /// 第二分支先出现在源码，实际线顺序必须按特性排序。
        /// </summary>
        [UaField(1)]
        public long[]? Numbers { get; set; }

        /// <summary>
        /// 第一分支允许 null 字符串正文。
        /// </summary>
        [UaField(0)]
        public string? Text { get; set; }
    }

    /// <summary>
    /// 矩阵与派生字段在同一结构中使用固定秩和实际 ExtensionObject 编码身份。
    /// </summary>
    [UaDataType(NamespaceUri, "s=CSharp.Matrix", BinaryEncodingId = "s=CSharp.Matrix.Binary", ModelNamespace = ModelNamespace, ModelName = ModelName)]
    internal sealed class Matrix
    {
        /// <summary>
        /// 原生二维声明在生成值中使用 UaMatrix 保存元素与维度。
        /// </summary>
        [UaField(0)]
        public double[,]? Grid { get; set; }

        /// <summary>
        /// 抽象父类型通过具体 ExtensionObject 身份传输。
        /// </summary>
        [UaField(1, DataType = typeof(Base), AllowSubtypes = true)]
        public UaExtensionObject Child { get; set; }
    }

    /// <summary>
    /// UInt64 位集合声明保存位索引，生成的 flags 才转换为实际位掩码。
    /// </summary>
    [UaDataType(NamespaceUri, "s=CSharp.Flags", Kind = UaTypeKind.IntegerOptionSet, ModelNamespace = ModelNamespace, ModelName = ModelName)]
    [JsonConverter(typeof(JsonStringEnumConverter<Flags>))]
    internal enum Flags : ulong
    {
        /// <summary>
        /// 最低位索引为零。
        /// </summary>
        Low = 0,

        /// <summary>
        /// 最高位索引不经过 signed 掩码转换。
        /// </summary>
        [UaEnumValue(DisplayLocale = "zh-CN", Description = "", DescriptionLocale = "en")]
        High = sizeof(ulong) * 8 - 1
    }

    /// <summary>
    /// 结构位集合声明生成 Value 与 ValidBits，而枚举数值保留位索引。
    /// </summary>
    [UaDataType(NamespaceUri, "s=CSharp.Features", BinaryEncodingId = "s=CSharp.Features.Binary", Kind = UaTypeKind.OptionSet,
        ModelNamespace = ModelNamespace, ModelName = ModelName)]
    [JsonConverter(typeof(JsonStringEnumConverter<Features>))]
    internal enum Features
    {
        /// <summary>
        /// 首个有效位可以独立设置或清除。
        /// </summary>
        Ready = 0,

        /// <summary>
        /// 跨字节位要求按需增长而不更改其它位。
        /// </summary>
        [UaEnumValue(DisplayName = "", DescriptionLocale = "en")]
        Extended = 9
    }

    /// <summary>
    /// 非标准 namespace 中的零数值身份是有效别名，不是空 NodeId。
    /// </summary>
    [UaDataType(NamespaceUri, "i=0", Kind = UaTypeKind.ScalarAlias, StorageType = typeof(uint), ModelNamespace = ModelNamespace, ModelName = ModelName)]
    internal sealed class ZeroNumeric
    {
    }

    /// <summary>
    /// 非标准 namespace 中的空字符串身份与其它标识形式独立。
    /// </summary>
    [UaDataType(NamespaceUri, "s=", Kind = UaTypeKind.ScalarAlias, StorageType = typeof(int), ModelNamespace = ModelNamespace, ModelName = ModelName)]
    internal sealed class EmptyText
    {
    }

    /// <summary>
    /// 全零 GUID 在业务 URI 中仍是合法非空节点身份。
    /// </summary>
    [UaDataType(NamespaceUri, "g=00000000-0000-0000-0000-000000000000", Kind = UaTypeKind.ScalarAlias, StorageType = typeof(int), ModelNamespace = ModelNamespace, ModelName = ModelName)]
    internal sealed class EmptyGuid
    {
    }

    /// <summary>
    /// 空 opaque 标识不与空字符串或零数值折叠。
    /// </summary>
    [UaDataType(NamespaceUri, "b=", Kind = UaTypeKind.ScalarAlias, StorageType = typeof(int), ModelNamespace = ModelNamespace, ModelName = ModelName)]
    internal sealed class EmptyOpaque
    {
    }

    /// <summary>
    /// 相同 CLR 表达的不同协议类型必须保留显式声明，矩阵元素也可以独立指定。
    /// </summary>
    [UaDataType(NamespaceUri, "s=CSharp.Storage", BinaryEncodingId = "s=CSharp.Storage.Binary", ModelNamespace = ModelNamespace, ModelName = ModelName)]
    internal sealed class Storage
    {
        /// <summary>
        /// 普通 byte 数组缺省表示单个 ByteString。
        /// </summary>
        [UaField(0)]
        public byte[]? Bytes { get; set; }

        /// <summary>
        /// 显式 Byte 类型将 byte 数组声明为一维 Byte 数组。
        /// </summary>
        [UaField(1, BuiltInType = UaBuiltInType.Byte)]
        public byte[]? ByteArray { get; set; }

        /// <summary>
        /// 状态码与 UInt32 存储相同，但协议 DataType 不同。
        /// </summary>
        [UaField(2, BuiltInType = UaBuiltInType.StatusCode)]
        public uint Status = default;

        /// <summary>
        /// XML 正文使用字符串存储而不丢失 XmlElement 类型身份。
        /// </summary>
        [UaField(3, BuiltInType = UaBuiltInType.XmlElement)]
        public string? Xml { get; set; }

        /// <summary>
        /// 显式矩阵容器必须声明元素类型和实际秩。
        /// </summary>
        [UaField(4, DataType = typeof(double), ValueRank = 2)]
        public UaMatrix? Grid { get; set; }

        /// <summary>
        /// C# 空标记类只是别名声明，生成字段沿用其实际 UInt32 存储。
        /// </summary>
        [UaField(5)]
        public ZeroNumeric? Alias { get; set; }
    }

    /// <summary>三个可选子类型字段分别约束为抽象父声明，空字段不参与当前线正文。</summary>
    [UaDataType(NamespaceUri, "s=CSharp.Constrained", BinaryEncodingId = "s=CSharp.Constrained.Binary",
        XmlEncodingId = "s=CSharp.Constrained.Xml", ModelNamespace = ModelNamespace, ModelName = ModelName)]
    internal sealed class Constrained
    {
        /// <summary>标量扩展必须具有父声明或其派生类型的已知编码。</summary>
        [UaField(0, DataType = typeof(Base), AllowSubtypes = true, IsOptional = true)]
        public UaExtensionObject Scalar { get; set; }

        /// <summary>数组允许空引用，但每个已知编码均服从相同父类型约束。</summary>
        [UaField(1, DataType = typeof(Base), AllowSubtypes = true, IsOptional = true)]
        public UaExtensionObject[]? Array { get; set; }

        /// <summary>矩阵保留二维形状，平面元素的编码身份不因容器而失去约束。</summary>
        [UaField(2, DataType = typeof(Base), AllowSubtypes = true, IsOptional = true, ValueRank = 2)]
        public UaMatrix? Matrix { get; set; }
    }

    /// <summary>外部生成绑定通过内联结构包含子类型字段，用于核对约束沿跨模型依赖传播。</summary>
    [UaDataType(NamespaceUri, "s=CSharp.ConstrainedOuter", BinaryEncodingId = "s=CSharp.ConstrainedOuter.Binary",
        XmlEncodingId = "s=CSharp.ConstrainedOuter.Xml", ModelNamespace = ModelNamespace, ModelName = "CSharpNestedModel")]
    internal sealed class ConstrainedOuter
    {
        /// <summary>单个内联结构不额外封装 ExtensionObject，仍需验证其内部字段。</summary>
        [UaField(0)]
        public Constrained? Child { get; set; }

        /// <summary>结构数组中的每个元素都进入所属模型的静态验证分支。</summary>
        [UaField(1)]
        public Constrained[]? Children { get; set; }

        /// <summary>二维结构容器验证维度和真实元素存储，不能通过矩阵绕过嵌套约束。</summary>
        [UaField(2, DataType = typeof(Constrained), ValueRank = 2)]
        public UaMatrix? Grid { get; set; }
    }

    /// <summary>Union 的三个分支共用同一父类型约束，只有已选中的分支参与验证。</summary>
    [UaDataType(NamespaceUri, "s=CSharp.ConstrainedChoice", BinaryEncodingId = "s=CSharp.ConstrainedChoice.Binary",
        XmlEncodingId = "s=CSharp.ConstrainedChoice.Xml", Kind = UaTypeKind.Union, ModelNamespace = ModelNamespace, ModelName = ModelName)]
    internal sealed class ConstrainedChoice
    {
        /// <summary>选择标量时使用真实具体编码。</summary>
        [UaField(0, DataType = typeof(Base), AllowSubtypes = true)]
        public UaExtensionObject Scalar { get; set; }

        /// <summary>选择数组时逐元素验证，其余未选中字段保持省略。</summary>
        [UaField(1, DataType = typeof(Base), AllowSubtypes = true)]
        public UaExtensionObject[]? Array { get; set; }

        /// <summary>选择矩阵时使用与标量完全相同的父声明。</summary>
        [UaField(2, DataType = typeof(Base), AllowSubtypes = true, ValueRank = 2)]
        public UaMatrix? Matrix { get; set; }
    }
}
