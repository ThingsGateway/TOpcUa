using System.Collections.Generic;

namespace TGateway.OpcUa;

/// <summary>
/// 显式注册业务 JSON 与 Binary 的同一字段合同，源生成和运行时描述器均不扫描程序集或创建动态类型。
/// </summary>
public interface IUaJsonModelCodec
{
    /// <summary>
    /// 注册时捕获的只读描述器目录，数据类型与 Binary 编码身份分别建立固定索引。
    /// </summary>
    IReadOnlyList<UaTypeDescriptor> Descriptors { get; }

    /// <summary>
    /// 在上下文发布前验证 URI 绑定，错误会话映射不能继续成为该模型的文本身份。
    /// </summary>
    void ValidateContext(UaTextEncodingContext context);

    /// <summary>
    /// 按注册时的同一描述器解码完整 Binary 正文并直接写入外层 JSON，拒绝陈旧描述器和错误编码身份。
    /// </summary>
    void WriteExtensionObject(UaJsonWriter writer, UaTypeDescriptor descriptor, UaExtensionObject value);

    /// <summary>
    /// 使用外层读取器的累计预算读取完整业务 JSON，将 Binary 正文写入调用方持有的有界缓冲。
    /// </summary>
    void ReadExtensionObject(ref UaJsonReader reader, UaTypeDescriptor descriptor, ref UaBinaryWriter writer);
}
