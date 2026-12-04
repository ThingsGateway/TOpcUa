namespace TGateway.OpcUa.Tests;

/// <summary>原始Union明确声明选择器，休眠分支不得被读取或意外加入正文。</summary>
[UaDataType(BoundPacket.NamespaceUri, "s=Choice", BinaryEncodingId = "s=Choice.Binary", Kind = UaTypeKind.Union,
    GenerateClassBinding = true, UnionSelectorMember = nameof(Selection), ModelNamespace = "TGateway.OpcUa.Models", ModelName = "NodeValueModel")]
internal sealed class BoundChoice
{
    /// <summary>休眠文本保留在业务对象中，读取未选中分支属于业务错误。</summary>
    private string? _text;
    /// <summary>休眠数组只在其分支选中时可读，生成器不得为了探测值而访问。</summary>
    private long[]? _numbers;
    /// <summary>零为空Union，一基编号对应显式字段顺序。</summary>
    public uint Selection { get; set; }
    /// <summary>被选中时允许存在的null文本。</summary>
    [UaField(0)]
    public string? Text { get => Selection == 1 ? _text : throw new System.InvalidOperationException("The text branch is inactive."); set => _text = value; }
    /// <summary>完整Int64数组不经过浮点转换。</summary>
    [UaField(1)]
    public long[]? Numbers { get => Selection == 2 ? _numbers : throw new System.InvalidOperationException("The numeric branch is inactive."); set => _numbers = value; }
}
