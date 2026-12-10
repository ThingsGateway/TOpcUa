using System.Collections.Generic;

namespace TGateway.OpcUa.Generators;

/// <summary>验证完成的 URI 和类型目录供源码输出借用，解析用的 XML 节点和引用索引随链接阶段退场。</summary>
internal readonly struct UaLinkedModel(List<string> namespaceUris, Dictionary<string, UaModelType> types)
{
    /// <summary>源 namespace 索引与生成代码中会话绑定槽的顺序相同。</summary>
    internal readonly List<string> NamespaceUris = namespaceUris;

    /// <summary>类型值包含已经展平的字段、显示元数据及编解码身份。</summary>
    internal readonly Dictionary<string, UaModelType> Types = types;
}
