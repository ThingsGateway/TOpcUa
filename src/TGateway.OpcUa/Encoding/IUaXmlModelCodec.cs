using System.Collections.Generic;

namespace TGateway.OpcUa;

/// <summary>
/// 显式注册业务 XML 字段与 Binary 正文的同一模型代次，源生成实现直接访问属性，不进行运行时反射。
/// </summary>
public interface IUaXmlModelCodec
{
    /// <summary>
    /// 注册时捕获不可变描述器集合，XML 和 Binary 编码节点分别建立索引。
    /// </summary>
    IReadOnlyList<UaTypeDescriptor> Descriptors { get; }

    /// <summary>
    /// 发布上下文前校验完整命名空间绑定，旧会话索引不能解释新模型。
    /// </summary>
    void ValidateContext(UaTextEncodingContext context);

    /// <summary>
    /// 校验准确 Binary 身份并直接写出包含类型根的 XML 正文，所有嵌套字段沿用外层预算。
    /// </summary>
    void WriteExtensionObject(UaXmlWriter writer, UaTypeDescriptor descriptor, UaExtensionObject value);

    /// <summary>
    /// 按准确 XML 根读取业务字段，将完整 Binary 正文写入外层读取器拥有的有界缓冲。
    /// </summary>
    void ReadExtensionObject(UaXmlReader reader, UaTypeDescriptor descriptor, ref UaBinaryWriter writer);
}

/// <summary>
/// 上下文发布时固定业务 XML codec 与描述器实例，后续模型替换不得静默改变已注册布局。
/// </summary>
internal readonly record struct UaXmlModelRegistration(IUaXmlModelCodec Codec, UaTypeDescriptor Descriptor);
