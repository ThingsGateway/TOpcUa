namespace TGateway.OpcUa.Generators;

/// <summary>
/// 为没有 StructureDefinition 的标准 Decimal 生成专用静态编解码，类型身份与 DTO DecimalDataType 分开。
/// </summary>
internal static class UaDecimalEmitter
{
    /// <summary>
    /// Binary 整数消费当前扩展正文剩余范围，文本保留 Scale 和十进制整数字符串，全部路径共享外层预算。
    /// </summary>
    internal static string Emit() => """
        #nullable enable
        using System;
        using System.Numerics;
        using TGateway.OpcUa.Protocol;

        namespace TGateway.OpcUa;

        /// <summary>
        /// Decimal 使用自身数据类型身份承载扩展正文，不发布虚构的 Binary 或 XML 编码节点。
        /// </summary>
        public sealed partial class UaDecimal : IUaEncodable
        {
            /// <summary>
            /// 标准特殊内置类型的扩展对象身份。
            /// </summary>
            public uint BinaryEncodingId => UaDataTypeIds.Decimal;

            /// <summary>
            /// 直接写出比例和无独立长度前缀的有符号小端整数。
            /// </summary>
            public void Encode(ref UaBinaryWriter writer) => UaDecimalCodec.WriteBinary(ref writer, this);
        }

        /// <summary>
        /// 源生成的 Decimal 三编码入口，不使用反射或运行时类型工厂。
        /// </summary>
        internal static class UaDecimalCodec
        {
            /// <summary>
            /// 整数长度仅由外层 ExtensionObject 给出，不能写入 DTO 的 ByteString 长度。
            /// </summary>
            internal static void WriteBinary(ref UaBinaryWriter writer, UaDecimal value)
            {
                writer.EnterStructure();
                try
                {
                    writer.WriteInt16(value.Scale);
                    writer.WriteSignedInteger(value.UnscaledValue);
                }
                finally
                {
                    writer.ExitStructure();
                }
            }

            /// <summary>
            /// 少于一个整数八位组的正文是无效 Decimal，不能恢复为零。
            /// </summary>
            internal static UaDecimal ReadBinary(ref UaBinaryReader reader)
            {
                reader.EnterStructure();
                try
                {
                    var scale = reader.ReadInt16();
                    return new UaDecimal(reader.ReadSignedInteger(), scale);
                }
                finally
                {
                    reader.ExitStructure();
                }
            }

            /// <summary>
            /// JSON 使用整数字符串保留任意精度，所有模式保留所需的比例和数值字段。
            /// </summary>
            internal static void WriteJson(UaJsonWriter writer, UaDecimal value, bool typeId)
            {
                var text = value.FormatInteger(writer.Limits);
                writer.StartObject();
                if (typeId)
                {
                    writer.WriteProperty("UaTypeId");
                    writer.WriteNodeId(new UaNodeId(UaDataTypeIds.Decimal));
                }
                writer.WriteProperty("Scale");
                writer.WriteInt16(value.Scale);
                writer.WriteProperty("Value");
                writer.WriteString(text);
                writer.EndObject();
            }

            /// <summary>
            /// 根身份、重复字段和整数字符串分别校验，未知字段依照标准模型规则跳过。
            /// </summary>
            internal static UaDecimal ReadJson(ref UaJsonReader reader)
            {
                reader.StartObject();
                ulong seen = 0;
                short scale = 0;
                var integer = BigInteger.Zero;
                while (reader.HasProperty)
                {
                    if (reader.PropertyEquals("UaTypeId"u8))
                    {
                        UaJsonReader.MarkField(ref seen, 0);
                        reader.ReadPropertyValue();
                        if (reader.ReadNodeId() != new UaNodeId(UaDataTypeIds.Decimal))
                            throw new UaException(UaStatusCodes.BadTypeMismatch, "The JSON Decimal type identity is invalid.");
                    }
                    else if (reader.PropertyEquals("Scale"u8))
                    {
                        UaJsonReader.MarkField(ref seen, 1);
                        reader.ReadPropertyValue();
                        scale = reader.ReadInt16();
                    }
                    else if (reader.PropertyEquals("Value"u8))
                    {
                        UaJsonReader.MarkField(ref seen, 2);
                        reader.ReadPropertyValue();
                        var text = reader.ReadString();
                        reader.ClaimAllocation(32L + (text?.Length ?? 0));
                        integer = UaDecimal.ParseInteger(text, reader.Limits);
                    }
                    else
                    {
                        reader.SkipProperty();
                    }
                }
                reader.EndObject();
                reader.ClaimAllocation(48);
                return new UaDecimal(integer, scale);
            }

            /// <summary>
            /// XML 整数采用精确文本，不能将其当作 DecimalDataType.Value 的 Base64 字节串。
            /// </summary>
            internal static void WriteXml(UaXmlWriter writer, UaDecimal value)
            {
                var text = value.FormatInteger(writer.Limits);
                writer.StartElement("Decimal");
                writer.WriteInt16("Scale", value.Scale);
                writer.WriteString("Value", text);
                writer.EndElement();
            }

            /// <summary>
            /// XML 根和各字段使用标准 Types 命名空间，重复字段不能覆盖先前已读值。
            /// </summary>
            internal static UaDecimal ReadXml(UaXmlReader reader)
            {
                var present = reader.StartElement("Decimal");
                ulong seen = 0;
                short scale = 0;
                var integer = BigInteger.Zero;
                while (present && reader.HasElement)
                {
                    if (reader.HasName("Scale"))
                    {
                        UaXmlReader.MarkField(ref seen, 0);
                        scale = reader.ReadInt16("Scale");
                    }
                    else if (reader.HasName("Value"))
                    {
                        UaXmlReader.MarkField(ref seen, 1);
                        var text = reader.ReadString("Value");
                        reader.ClaimAllocation(32L + (text?.Length ?? 0));
                        integer = UaDecimal.ParseInteger(text, reader.Limits);
                    }
                    else
                    {
                        reader.SkipElement();
                    }
                }
                reader.EndElement();
                reader.ClaimAllocation(48);
                return new UaDecimal(integer, scale);
            }
        }
        """;
}
