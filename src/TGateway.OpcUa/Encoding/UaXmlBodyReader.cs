using System;
using System.Xml;

namespace TGateway.OpcUa;

/// <summary>
/// 借用现有词法器提取内联正文，在 BCL 逐节点复制时检查真实深度，避免重新解析已读正文。
/// </summary>
internal sealed class UaXmlBodyReader : XmlReader
{
    /// <summary>输入及其生命周期由外层消息读取器持有，本视图不关闭或替换它。</summary>
    private readonly XmlReader _source;

    /// <summary>深度沿用完整消息的绝对位置，不能从正文根重新计数。</summary>
    private readonly int _maximumDepth;

    /// <summary>每个消息首次提取正文时创建一次视图，后续正文复用同一词法位置。</summary>
    internal UaXmlBodyReader(XmlReader source, int maximumDepth)
    {
        _source = source;
        _maximumDepth = maximumDepth;
    }

    /// <summary>向 BCL 暴露原始节点种类，保持 CDATA 和空白的复制语义。</summary>
    public override XmlNodeType NodeType => _source.NodeType;

    /// <summary>名称直接复用原词法器已经原子化的结果。</summary>
    public override string Name => _source.Name;

    /// <summary>元素本地名保持原始身份。</summary>
    public override string LocalName => _source.LocalName;

    /// <summary>继承命名空间由原词法器解析，正文输出仍由 BCL 补足声明。</summary>
    public override string NamespaceURI => _source.NamespaceURI;

    /// <summary>保留输入前缀，避免人为重新分配命名空间别名。</summary>
    public override string Prefix => _source.Prefix;

    /// <summary>文本与属性值直接来自原词法器的严格 XML 解码。</summary>
    public override string Value => _source.Value;

    /// <summary>完整消息的绝对深度用于正文内外统一配额。</summary>
    public override int Depth => _source.Depth;

    /// <summary>保留词法器已有的基准 URI。</summary>
    public override string BaseURI => _source.BaseURI;

    /// <summary>自闭合标记与显式结束元素按原输入复制。</summary>
    public override bool IsEmptyElement => _source.IsEmptyElement;

    /// <summary>默认属性判断保持 BCL 复制选项的既有行为。</summary>
    public override bool IsDefault => _source.IsDefault;

    /// <summary>属性引号的词法信息沿用底层解析器。</summary>
    public override char QuoteChar => _source.QuoteChar;

    /// <summary>正文中的继承 xml:space 信息不在视图层丢弃。</summary>
    public override XmlSpace XmlSpace => _source.XmlSpace;

    /// <summary>正文中的继承语言信息由底层解析器维护。</summary>
    public override string XmlLang => _source.XmlLang;

    /// <summary>属性数量由当前实际节点提供。</summary>
    public override int AttributeCount => _source.AttributeCount;

    /// <summary>完成状态仍属于同一个消息输入。</summary>
    public override bool EOF => _source.EOF;

    /// <summary>复制正文不会创建第二套读取状态机。</summary>
    public override ReadState ReadState => _source.ReadState;

    /// <summary>名称表保持同一消息作用域，未知名称不会跨消息保留。</summary>
    public override XmlNameTable NameTable => _source.NameTable;

    /// <summary>原解析器支持分块文本时继续使用它，避免额外物化大文本。</summary>
    public override bool CanReadValueChunk => _source.CanReadValueChunk;

    /// <summary>按完整名称读取属性，沿用命名空间解析规则。</summary>
    public override string? GetAttribute(string name) => _source.GetAttribute(name);

    /// <summary>按展开名称读取属性，不将前缀当作身份。</summary>
    public override string? GetAttribute(string name, string? namespaceURI) => _source.GetAttribute(name, namespaceURI);

    /// <summary>复制属性时沿用底层原始顺序及索引检查。</summary>
    public override string GetAttribute(int i) => _source.GetAttribute(i);

    /// <summary>属性导航只移动原词法位置，不推进元素。</summary>
    public override bool MoveToAttribute(string name) => _source.MoveToAttribute(name);

    /// <summary>展开名称导航保持同一个属性集合。</summary>
    public override bool MoveToAttribute(string name, string? ns) => _source.MoveToAttribute(name, ns);

    /// <summary>BCL 复制器从原节点的首个属性开始枚举。</summary>
    public override bool MoveToFirstAttribute() => _source.MoveToFirstAttribute();

    /// <summary>属性枚举保留底层终止状态。</summary>
    public override bool MoveToNextAttribute() => _source.MoveToNextAttribute();

    /// <summary>完成属性复制后回到所属元素。</summary>
    public override bool MoveToElement() => _source.MoveToElement();

    /// <summary>属性内文本由原解析器读取，实体规则保持一致。</summary>
    public override bool ReadAttributeValue() => _source.ReadAttributeValue();

    /// <summary>每次推进都检查完整消息深度，BCL 的正文复制不能跳过该检查。</summary>
    public override bool Read()
    {
        var present = _source.Read();
        if ((long)_source.Depth + (_source.NodeType == XmlNodeType.Element ? 1 : 0) > _maximumDepth)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The XML body exceeds its nesting limit.");
        return present;
    }

    /// <summary>文本分块保持底层消费进度，仅借用调用方缓冲。</summary>
    public override int ReadValueChunk(char[] buffer, int index, int count) => _source.ReadValueChunk(buffer, index, count);

    /// <summary>查找当前有效的命名空间声明。</summary>
    public override string? LookupNamespace(string prefix) => _source.LookupNamespace(prefix);

    /// <summary>实体处理交给已禁用 DTD 的原解析器，不提供额外解析入口。</summary>
    public override void ResolveEntity() => _source.ResolveEntity();

    /// <summary>本视图借用外层输入，只有消息读取器负责释放底层资源。</summary>
    public override void Close()
    {
    }
}
