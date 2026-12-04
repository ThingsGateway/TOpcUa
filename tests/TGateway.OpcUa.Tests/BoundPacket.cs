namespace TGateway.OpcUa.Tests;

/// <summary>应用实际持有的业务class，源生成绑定直接读取它的成员，不要求先构造专用协议Value。</summary>
[UaDataType(BoundPacket.NamespaceUri, "s=Packet", BinaryEncodingId = "s=Packet.Binary", GenerateClassBinding = true,
    ModelNamespace = "TGateway.OpcUa.Models", ModelName = "NodeValueModel")]
internal sealed class BoundPacket
{
    /// <summary>不存在时不可读取的业务文本，生成投影须先检查存在位。</summary>
    private string? _note;
    /// <summary>业务模型URI与会话索引独立，测试故意在前面插入其它命名空间。</summary>
    internal const string NamespaceUri = "urn:test:node:values";
    /// <summary>完整UInt64计数不能经过Double或String节点替代。</summary>
    [UaField(0)]
    public ulong Sequence { get; set; }
    /// <summary>数组分别保持null、空和有效元素，节点发布后不再借用可变源数组。</summary>
    [UaField(1)]
    public double[]? Samples { get; set; }
    /// <summary>显式存在位允许存在的null文本。</summary>
    [UaField(2, IsOptional = true, PresenceMember = nameof(HasNote))]
    public string? Note { get => HasNote ? _note : throw new System.InvalidOperationException("The optional note is absent."); set => _note = value; }
    /// <summary>控制成员只影响存在位，不作为独立协议字段。</summary>
    public bool HasNote { get; set; }
    /// <summary>可空数值缺省为缺失，存在时保留准确Int32。</summary>
    [UaField(3, IsOptional = true)]
    public int? Count { get; set; }
    /// <summary>嵌套原始class复用同一投影深度，不调用反射。</summary>
    [UaField(4)]
    public BoundReading? Reading { get; set; }
    /// <summary>结构数组创建准确生成元素存储，不能退化为object数组。</summary>
    [UaField(5)]
    public BoundReading[]? Readings { get; set; }
    /// <summary>多维CLR数组展平并保留真实二维形状。</summary>
    [UaField(6)]
    public double[,]? Grid { get; set; }
    /// <summary>递归业务对象在深度预算内表达可选结构，循环值必须拒绝。</summary>
    [UaField(7, IsOptional = true, PresenceMember = nameof(HasNext))]
    public BoundPacket? Next { get; set; }
    /// <summary>递归字段存在位与null引用各自保留。</summary>
    public bool HasNext { get; set; }
}
