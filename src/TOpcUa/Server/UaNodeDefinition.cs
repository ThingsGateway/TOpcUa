namespace TOpcUa;

/// <summary>按需保存类型节点的编码定义，普通变量无需内嵌整份扩展对象。</summary>
internal sealed class UaNodeDefinition
{
    /// <summary>编码正文归类型节点所有，属性读取继续复制可变字节。</summary>
    internal UaExtensionObject Value { get; }

    /// <summary>接收已经取得所有权的编码定义。</summary>
    internal UaNodeDefinition(UaExtensionObject value) => Value = value;
}
