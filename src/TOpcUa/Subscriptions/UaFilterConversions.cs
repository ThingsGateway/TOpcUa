using System;
using System.Globalization;
using System.Text;
using System.Xml;

namespace TOpcUa;

/// <summary>
/// 过滤器的内置类型转换；标量使用固定分支，数组读取和构造由同一协议内置表生成。
/// </summary>
internal static partial class UaFilterConversions
{
    /// <summary>
    /// 状态码高十六位为状态值，转换为 UInt16 时不包含低位数据值信息。
    /// </summary>
    private const int StatusValueShift = sizeof(ushort) * 8;
    /// <summary>
    /// GUID 的字节串转换固定为十六字节，与 Binary GUID 的混合字节序相同。
    /// </summary>
    private const int GuidByteLength = 16;
    /// <summary>
    /// URI 百分号编码必须是有效 UTF-8，不能把损坏序列替换后变成另一命名空间身份。
    /// </summary>
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    /// <summary>
    /// 标准及自定义派生类型沿服务器模型解析，空操作数及非法目标不产生伪转换结果。
    /// </summary>
    internal static UaVariant Cast(UaVariant value, UaNodeId target, UaAddressSpace space, ref int budget)
    {
        var type = space.FilterStorageType(target);
        if (value.IsArray && value.Type != type && type is not (UaBuiltInType.Variant or UaBuiltInType.Null) && value.Value is Array array)
        {
            if (array.Length > budget)
                throw new UaException(UaStatusCodes.BadQueryTooComplex, "The event filter conversion work limit was exceeded.");
            budget -= array.Length;
        }
        return ConvertValue(value, type);
    }

    /// <summary>
    /// 已解析的内置目标供比较与位运算复用，不为标准类型重复查模型父链。
    /// </summary>
    internal static UaVariant ConvertValue(UaVariant value, UaBuiltInType type)
    {
        if (type == UaBuiltInType.Null || UaFilterOperations.IsNull(value))
            return default;
        if (type == value.Type || type == UaBuiltInType.Variant)
            return value;
        if (value.IsArray)
            return value.Value is Array array && array.Length <= UaEncodingLimits.Default.MaxArrayLength
                && (value.Type == UaBuiltInType.Variant || Supported(value.Type, type)) ? ConvertArray(value, type) : default;
        return ConvertScalar(value, type);
    }

    /// <summary>
    /// 转换表限制显式和隐式转换的共同合法域；XML、状态文本等禁止转换不会借助 CLR ToString 绕过。
    /// </summary>
    private static bool Supported(UaBuiltInType source, UaBuiltInType target)
    {
        if (source == target || target == UaBuiltInType.Variant)
            return true;
        if (source is >= UaBuiltInType.Boolean and <= UaBuiltInType.Double)
            return target is >= UaBuiltInType.Boolean and <= UaBuiltInType.String
                || target == UaBuiltInType.StatusCode && source is UaBuiltInType.UInt16 or UaBuiltInType.Int32
                    or UaBuiltInType.UInt32 or UaBuiltInType.Int64 or UaBuiltInType.UInt64;
        return source switch
        {
            UaBuiltInType.String => target is >= UaBuiltInType.Boolean and <= UaBuiltInType.Guid
                or UaBuiltInType.NodeId or UaBuiltInType.ExpandedNodeId or UaBuiltInType.QualifiedName or UaBuiltInType.LocalizedText,
            UaBuiltInType.DateTime => target == UaBuiltInType.String,
            UaBuiltInType.Guid => target is UaBuiltInType.String or UaBuiltInType.ByteString,
            UaBuiltInType.ByteString => target == UaBuiltInType.Guid,
            UaBuiltInType.NodeId => target is UaBuiltInType.String or UaBuiltInType.ExpandedNodeId,
            UaBuiltInType.ExpandedNodeId => target is UaBuiltInType.String or UaBuiltInType.NodeId,
            UaBuiltInType.StatusCode => target is UaBuiltInType.UInt16 or UaBuiltInType.Int32 or UaBuiltInType.UInt32 or UaBuiltInType.Int64 or UaBuiltInType.UInt64,
            UaBuiltInType.QualifiedName => target is UaBuiltInType.String or UaBuiltInType.LocalizedText,
            UaBuiltInType.LocalizedText => target == UaBuiltInType.String,
            _ => false
        };
    }

    /// <summary>
    /// 格式、范围或不支持的存储产生空值，不能使一个监控项中断其他监控项；所有文字数值采用 XML 词法。
    /// </summary>
    private static UaVariant ConvertScalar(UaVariant value, UaBuiltInType target)
    {
        if (value.IsArray || UaFilterOperations.IsNull(value) || !Supported(value.Type, target))
            return default;
        if (value.Type == target || target == UaBuiltInType.Variant)
            return value;
        try
        {
            if (target == UaBuiltInType.String)
                return new UaVariant(target, Format(value));
            if (value.Type == UaBuiltInType.String)
                return Parse((string)value.Value!, target);
            if (target is >= UaBuiltInType.Boolean and <= UaBuiltInType.Double)
            {
                if (value.Type == UaBuiltInType.StatusCode)
                {
                    var code = value.GetStatusCode();
                    return target == UaBuiltInType.UInt16 ? UaVariant.FromUInt16((ushort)(code >> StatusValueShift))
                        : Numeric(UaVariant.FromUInt32(code), target);
                }
                return Numeric(value, target);
            }
            return target switch
            {
                UaBuiltInType.StatusCode => UaVariant.FromStatusCode(value.Type == UaBuiltInType.UInt16
                    ? (uint)value.GetUInt16() << StatusValueShift : Numeric(value, UaBuiltInType.UInt32).GetUInt32()),
                UaBuiltInType.Guid when value.Value is byte[] bytes && bytes.Length == GuidByteLength => new UaVariant(target, new Guid(bytes)),
                UaBuiltInType.ByteString when value.Value is Guid guid => new UaVariant(target, guid.ToByteArray()),
                UaBuiltInType.ExpandedNodeId when value.Value is UaNodeId node => new UaVariant(target, new UaExpandedNodeId(node)),
                UaBuiltInType.NodeId when value.Value is UaExpandedNodeId expanded && expanded.ServerIndex == 0
                    && string.IsNullOrEmpty(expanded.NamespaceUri) => new UaVariant(target, expanded.NodeId),
                UaBuiltInType.LocalizedText when value.Value is UaQualifiedName name => new UaVariant(target, new UaLocalizedText(name.Name)),
                _ => default
            };
        }
        catch (Exception exception) when (exception is FormatException or OverflowException or InvalidCastException or ArgumentException)
        {
            return default;
        }
    }

    /// <summary>
    /// 使用 CLR 的有界数值转换和中点取偶，整数不先转成 double，UInt64 高位不会提前损失。
    /// </summary>
    private static UaVariant Numeric(UaVariant value, UaBuiltInType target)
    {
        if (value.Type is UaBuiltInType.Float or UaBuiltInType.Double)
            return Floating(value.Type == UaBuiltInType.Float ? value.GetFloat() : value.GetDouble(), target);
        var source = value.Type switch
        {
            UaBuiltInType.Boolean => value.GetBoolean() ? decimal.One : decimal.Zero,
            UaBuiltInType.SByte => value.GetSByte(),
            UaBuiltInType.Byte => value.GetByte(),
            UaBuiltInType.Int16 => value.GetInt16(),
            UaBuiltInType.UInt16 => value.GetUInt16(),
            UaBuiltInType.Int32 => value.GetInt32(),
            UaBuiltInType.UInt32 => value.GetUInt32(),
            UaBuiltInType.Int64 => value.GetInt64(),
            UaBuiltInType.UInt64 => value.GetUInt64(),
            _ => throw new InvalidCastException("The filter value is not numeric.")
        };
        return target switch
        {
            UaBuiltInType.Boolean => UaVariant.FromBoolean(source != decimal.Zero),
            UaBuiltInType.SByte => UaVariant.FromSByte(Convert.ToSByte(source)),
            UaBuiltInType.Byte => UaVariant.FromByte(Convert.ToByte(source)),
            UaBuiltInType.Int16 => UaVariant.FromInt16(Convert.ToInt16(source)),
            UaBuiltInType.UInt16 => UaVariant.FromUInt16(Convert.ToUInt16(source)),
            UaBuiltInType.Int32 => UaVariant.FromInt32(Convert.ToInt32(source)),
            UaBuiltInType.UInt32 => UaVariant.FromUInt32(Convert.ToUInt32(source)),
            UaBuiltInType.Int64 => UaVariant.FromInt64(Convert.ToInt64(source)),
            UaBuiltInType.UInt64 => UaVariant.FromUInt64(Convert.ToUInt64(source)),
            UaBuiltInType.Float => UaVariant.FromFloat((float)source),
            UaBuiltInType.Double => UaVariant.FromDouble((double)source),
            _ => default
        };
    }

    /// <summary>
    /// 浮点直接调用有界转换，避免先转 decimal 引入十五位有效数字截断；非有限整数转换按异常返回空。
    /// </summary>
    private static UaVariant Floating(double source, UaBuiltInType target)
    {
        return target switch
        {
            UaBuiltInType.Boolean => UaVariant.FromBoolean(source != 0),
            UaBuiltInType.SByte => UaVariant.FromSByte(Convert.ToSByte(source)),
            UaBuiltInType.Byte => UaVariant.FromByte(Convert.ToByte(source)),
            UaBuiltInType.Int16 => UaVariant.FromInt16(Convert.ToInt16(source)),
            UaBuiltInType.UInt16 => UaVariant.FromUInt16(Convert.ToUInt16(source)),
            UaBuiltInType.Int32 => UaVariant.FromInt32(Convert.ToInt32(source)),
            UaBuiltInType.UInt32 => UaVariant.FromUInt32(Convert.ToUInt32(source)),
            UaBuiltInType.Int64 => UaVariant.FromInt64(Convert.ToInt64(source)),
            UaBuiltInType.UInt64 => UaVariant.FromUInt64(Convert.ToUInt64(source)),
            UaBuiltInType.Float => UaVariant.FromFloat((float)source),
            UaBuiltInType.Double => UaVariant.FromDouble(source),
            _ => default
        };
    }

    /// <summary>
    /// XML 词法保留 true/false、INF、NaN 及往返浮点精度；限定名和扩展节点使用协议身份文字。
    /// </summary>
    private static string? Format(UaVariant value)
    {
        return value.Type switch
        {
            UaBuiltInType.Boolean => XmlConvert.ToString(value.GetBoolean()),
            UaBuiltInType.SByte => XmlConvert.ToString(value.GetSByte()),
            UaBuiltInType.Byte => XmlConvert.ToString(value.GetByte()),
            UaBuiltInType.Int16 => XmlConvert.ToString(value.GetInt16()),
            UaBuiltInType.UInt16 => XmlConvert.ToString(value.GetUInt16()),
            UaBuiltInType.Int32 => XmlConvert.ToString(value.GetInt32()),
            UaBuiltInType.UInt32 => XmlConvert.ToString(value.GetUInt32()),
            UaBuiltInType.Int64 => XmlConvert.ToString(value.GetInt64()),
            UaBuiltInType.UInt64 => XmlConvert.ToString(value.GetUInt64()),
            UaBuiltInType.Float => XmlConvert.ToString(value.GetFloat()),
            UaBuiltInType.Double => XmlConvert.ToString(value.GetDouble()),
            UaBuiltInType.DateTime => XmlConvert.ToString(Utc(value.GetDateTime()), XmlDateTimeSerializationMode.Utc),
            UaBuiltInType.Guid when value.Value is Guid guid => guid.ToString("D"),
            UaBuiltInType.NodeId when value.Value is UaNodeId node => node.ToString(),
            UaBuiltInType.ExpandedNodeId when value.Value is UaExpandedNodeId node => FormatExpanded(node),
            UaBuiltInType.QualifiedName when value.Value is UaQualifiedName name => name.NamespaceIndex == 0 ? name.Name
                : name.NamespaceIndex.ToString(CultureInfo.InvariantCulture) + ":" + name.Name,
            UaBuiltInType.LocalizedText when value.TryGetLocalizedText(out var text) => text.Text,
            _ => null
        };
    }

    /// <summary>
    /// 解析转换表允许的文本目标，状态码、XML 和字节串不属于允许的文本转换。
    /// </summary>
    private static UaVariant Parse(string text, UaBuiltInType target)
    {
        return target switch
        {
            UaBuiltInType.Boolean => UaVariant.FromBoolean(XmlConvert.ToBoolean(text)),
            UaBuiltInType.SByte => UaVariant.FromSByte(XmlConvert.ToSByte(text)),
            UaBuiltInType.Byte => UaVariant.FromByte(XmlConvert.ToByte(text)),
            UaBuiltInType.Int16 => UaVariant.FromInt16(XmlConvert.ToInt16(text)),
            UaBuiltInType.UInt16 => UaVariant.FromUInt16(XmlConvert.ToUInt16(text)),
            UaBuiltInType.Int32 => UaVariant.FromInt32(XmlConvert.ToInt32(text)),
            UaBuiltInType.UInt32 => UaVariant.FromUInt32(XmlConvert.ToUInt32(text)),
            UaBuiltInType.Int64 => UaVariant.FromInt64(XmlConvert.ToInt64(text)),
            UaBuiltInType.UInt64 => UaVariant.FromUInt64(XmlConvert.ToUInt64(text)),
            UaBuiltInType.Float => UaVariant.FromFloat(XmlConvert.ToSingle(text)),
            UaBuiltInType.Double => UaVariant.FromDouble(XmlConvert.ToDouble(text)),
            UaBuiltInType.DateTime => UaVariant.FromDateTime(XmlConvert.ToDateTime(text, XmlDateTimeSerializationMode.Utc)),
            UaBuiltInType.Guid => new UaVariant(target, Guid.Parse(text)),
            UaBuiltInType.NodeId => new UaVariant(target, UaNodeId.Parse(text)),
            UaBuiltInType.ExpandedNodeId => new UaVariant(target, ParseExpanded(text)),
            UaBuiltInType.QualifiedName => new UaVariant(target, ParseName(text)),
            UaBuiltInType.LocalizedText => new UaVariant(target, new UaLocalizedText(text)),
            _ => default
        };
    }

    /// <summary>
    /// 只有有效十六位十进制前缀才解释为 namespace，其他冒号属于名称正文。
    /// </summary>
    private static UaQualifiedName ParseName(string text)
    {
        var separator = text.IndexOf(':');
        return separator > 0 && separator < text.Length - 1
            && ushort.TryParse(text.AsSpan(0, separator), NumberStyles.None, CultureInfo.InvariantCulture, out var index)
            ? new UaQualifiedName(index, text[(separator + 1)..]) : new UaQualifiedName(0, text);
    }

    /// <summary>
    /// 与 Binary 日期合同一致，本地时间归一到 UTC，未指定时区的内部值按 UTC ticks 解释。
    /// </summary>
    internal static DateTime Utc(DateTime value) => value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : DateTime.SpecifyKind(value, DateTimeKind.Utc);

    /// <summary>
    /// URI 存在时清除内部 namespace 索引，服务器索引与字符串标识正文分别保留。
    /// </summary>
    private static UaExpandedNodeId ParseExpanded(string text)
    {
        uint server = 0;
        string? uri = null;
        if (text.StartsWith("svr=", StringComparison.Ordinal))
        {
            var end = text.IndexOf(';');
            if (end < 0 || !uint.TryParse(text.AsSpan(4, end - 4), NumberStyles.None, CultureInfo.InvariantCulture, out server))
                throw new FormatException("Invalid expanded NodeId server index.");
            text = text[(end + 1)..];
        }
        if (text.StartsWith("nsu=", StringComparison.Ordinal))
        {
            var end = text.IndexOf(';');
            if (end < 0)
                throw new FormatException("Invalid expanded NodeId namespace URI.");
            uri = DecodeUri(text[4..end]);
            if (string.IsNullOrWhiteSpace(uri))
                throw new FormatException("An expanded NodeId namespace URI cannot be empty.");
            text = text[(end + 1)..];
        }
        var node = UaNodeId.Parse(text);
        if (uri != null && node.NamespaceIndex != 0)
            throw new FormatException("An expanded NodeId URI cannot be combined with a namespace index.");
        return new UaExpandedNodeId(node, uri, server);
    }

    /// <summary>
    /// 只对 URI 中的百分号、分号和控制字符做 UTF-8 百分号编码；标识正文由 NodeId 自己格式化。
    /// </summary>
    private static string FormatExpanded(UaExpandedNodeId value)
    {
        var text = new StringBuilder();
        if (value.ServerIndex != 0)
            text.Append("svr=").Append(value.ServerIndex.ToString(CultureInfo.InvariantCulture)).Append(';');
        if (!string.IsNullOrEmpty(value.NamespaceUri))
        {
            text.Append("nsu=");
            foreach (var character in value.NamespaceUri)
                if (character is '%' or ';' || char.IsControl(character))
                    text.Append(Uri.EscapeDataString(character.ToString()));
                else
                    text.Append(character);
            text.Append(';');
        }
        var node = value.NodeId.ToString();
        if (!string.IsNullOrEmpty(value.NamespaceUri) && value.NodeId.NamespaceIndex != 0)
            node = node[(node.IndexOf(';') + 1)..];
        return text.Append(node).ToString();
    }

    /// <summary>
    /// 严格解码连续百分号字节，非法转义和非法 UTF-8 不得得到可接受但身份改变的 URI。
    /// </summary>
    private static string DecodeUri(string value)
    {
        if (!value.Contains('%'))
            return value;
        var text = new StringBuilder(value.Length);
        var bytes = new byte[value.Length / 3];
        for (var index = 0; index < value.Length;)
        {
            if (value[index] != '%')
            {
                text.Append(value[index++]);
                continue;
            }
            var count = 0;
            while (index < value.Length && value[index] == '%')
            {
                if (index + 2 >= value.Length || !byte.TryParse(value.AsSpan(index + 1, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var octet))
                    throw new FormatException("Invalid percent escape in an expanded NodeId URI.");
                bytes[count++] = octet;
                index += 3;
            }
            text.Append(StrictUtf8.GetString(bytes.AsSpan(0, count)));
        }
        return text.ToString();
    }
}
