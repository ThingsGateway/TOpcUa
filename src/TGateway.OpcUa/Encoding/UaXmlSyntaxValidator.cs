using System;
using System.IO;
using System.Text;
using System.Xml;

namespace TGateway.OpcUa;

/// <summary>
/// 在内联 XML 写入前验证单根、真实深度和外部实体禁令，不把不可信正文交给 WriteRaw 直接输出。
/// </summary>
internal static class UaXmlSyntaxValidator
{
    /// <summary>
    /// 计算实际 UTF-8 大小，拒绝非法代理项，文本预算不以 UTF-16 长度代替。
    /// </summary>
    internal static readonly UTF8Encoding Utf8 = new(false, true);

    /// <summary>
    /// 所有 XML 入口禁用 DTD、解析器和实体展开，并保留协议字符串内部空白。
    /// </summary>
    internal static XmlReaderSettings Settings(UaEncodingLimits limits) => new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        MaxCharactersInDocument = limits.MaxMessageLength,
        IgnoreComments = true,
        IgnoreProcessingInstructions = true,
        NameTable = new UaXmlNameTable(),
        CloseInput = true
    };

    /// <summary>
    /// 不允许 XML 声明、注释或第二个根冒充内联元素；深度包含该正文根与已有外层。
    /// </summary>
    internal static void Validate(string value, UaEncodingLimits limits, int outerDepth)
    {
        try
        {
            if (Utf8.GetByteCount(value) > limits.MaxMessageLength)
                throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The XML body exceeds its byte limit.");
            using var source = new StringReader(value);
            using var reader = XmlReader.Create(source, Settings(limits));
            if (reader.MoveToContent() != XmlNodeType.Element)
                throw new XmlException("The XML body must have one element.");
            do
            {
                if (reader.Depth + outerDepth + (reader.NodeType == XmlNodeType.Element ? 1 : 0) > limits.MaxDepth)
                    throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The XML body exceeds its nesting limit.");
            }
            while (reader.Read());
        }
        catch (Exception exception) when (exception is XmlException or EncoderFallbackException)
        {
            throw new UaException(UaStatusCodes.BadEncodingError, "The XML body is not a well-formed element.", exception);
        }
    }
}
