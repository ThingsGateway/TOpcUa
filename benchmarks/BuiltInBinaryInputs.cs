using System;
using System.Collections.Generic;

namespace TGateway.OpcUa.Benchmarks;

/// <summary>
/// 手工声明双方同义的内置值，不从任一被测解码器推导另一方的预期输入。
/// </summary>
internal static class BuiltInBinaryInputs
{
    /// <summary>
    /// 业务节点使用独立命名空间，标准数值身份始终由各自的具名常量提供。
    /// </summary>
    private const ushort BusinessNamespaceIndex = 1;

    /// <summary>
    /// 远程ExpandedNodeId的服务器索引与本地命名空间索引分别编码。
    /// </summary>
    private const uint RemoteServerIndex = 3;

    /// <summary>
    /// 未知扩展对象的标准Binary正文标记，不将其混入业务NodeId或状态常量。
    /// </summary>
    private const byte BinaryExtensionEncoding = 1;

    /// <summary>
    /// 未知扩展对象的标准XML正文标记，正文保留原始UTF-8字节。
    /// </summary>
    private const byte XmlExtensionEncoding = 2;

    /// <summary>
    /// XML包装使用固定合法片段，包含命名空间和多字节文本。
    /// </summary>
    private const string XmlValue = "<v xmlns=\"urn:TGateway.OpcUa:Benchmark\">中文</v>";

    /// <summary>
    /// 每个类型的四值向量同时形成数组和二维矩阵；Null与Variant数组另保留合法独立身份。
    /// </summary>
    internal static IEnumerable<BuiltInBinaryInput> Create(bool xmlCompatible = false, bool textCompatible = false)
    {
        var result = new List<BuiltInBinaryInput>();
        result.Add(new BuiltInBinaryInput("Null.Scalar", default, default));
        Add(result, UaBuiltInType.Boolean, new[] { true, false, true, false }, new[] { true, false, true, false },
            Opc.Ua.Variant.From, Opc.Ua.Variant.From, Opc.Ua.Variant.From, UaVariant.FromBoolean);
        Add(result, UaBuiltInType.SByte, new[] { sbyte.MinValue, sbyte.MaxValue, (sbyte)0, (sbyte)-1 },
            new[] { sbyte.MinValue, sbyte.MaxValue, (sbyte)0, (sbyte)-1 },
            Opc.Ua.Variant.From, Opc.Ua.Variant.From, Opc.Ua.Variant.From, UaVariant.FromSByte);
        Add(result, UaBuiltInType.Byte, new[] { byte.MaxValue, byte.MinValue, (byte)1, (byte)127 },
            new[] { byte.MaxValue, byte.MinValue, (byte)1, (byte)127 },
            Opc.Ua.Variant.From, Opc.Ua.Variant.From, Opc.Ua.Variant.From, UaVariant.FromByte);
        Add(result, UaBuiltInType.Int16, new[] { short.MinValue, short.MaxValue, (short)0, (short)-1 },
            new[] { short.MinValue, short.MaxValue, (short)0, (short)-1 },
            Opc.Ua.Variant.From, Opc.Ua.Variant.From, Opc.Ua.Variant.From, UaVariant.FromInt16);
        Add(result, UaBuiltInType.UInt16, new[] { ushort.MaxValue, ushort.MinValue, (ushort)1, (ushort)32768 },
            new[] { ushort.MaxValue, ushort.MinValue, (ushort)1, (ushort)32768 },
            Opc.Ua.Variant.From, Opc.Ua.Variant.From, Opc.Ua.Variant.From, UaVariant.FromUInt16);
        Add(result, UaBuiltInType.Int32, new[] { int.MinValue, int.MaxValue, 0, -1 },
            new[] { int.MinValue, int.MaxValue, 0, -1 },
            Opc.Ua.Variant.From, Opc.Ua.Variant.From, Opc.Ua.Variant.From, UaVariant.FromInt32);
        Add(result, UaBuiltInType.UInt32, new[] { uint.MaxValue, uint.MinValue, 1U, 1U << 31 },
            new[] { uint.MaxValue, uint.MinValue, 1U, 1U << 31 },
            Opc.Ua.Variant.From, Opc.Ua.Variant.From, Opc.Ua.Variant.From, UaVariant.FromUInt32);
        Add(result, UaBuiltInType.Int64, new[] { long.MinValue, long.MaxValue, 0L, -1L },
            new[] { long.MinValue, long.MaxValue, 0L, -1L },
            Opc.Ua.Variant.From, Opc.Ua.Variant.From, Opc.Ua.Variant.From, UaVariant.FromInt64);
        Add(result, UaBuiltInType.UInt64, new[] { ulong.MaxValue, ulong.MinValue, 1UL, 1UL << 63 },
            new[] { ulong.MaxValue, ulong.MinValue, 1UL, 1UL << 63 },
            Opc.Ua.Variant.From, Opc.Ua.Variant.From, Opc.Ua.Variant.From, UaVariant.FromUInt64);
        Add(result, UaBuiltInType.Float, new[] { float.NaN, float.NegativeInfinity, float.PositiveInfinity, -0.0F },
            new[] { float.NaN, float.NegativeInfinity, float.PositiveInfinity, -0.0F },
            Opc.Ua.Variant.From, Opc.Ua.Variant.From, Opc.Ua.Variant.From, UaVariant.FromFloat);
        Add(result, UaBuiltInType.Double, new[] { double.NaN, double.NegativeInfinity, double.PositiveInfinity, -0.0 },
            new[] { double.NaN, double.NegativeInfinity, double.PositiveInfinity, -0.0 },
            Opc.Ua.Variant.From, Opc.Ua.Variant.From, Opc.Ua.Variant.From, UaVariant.FromDouble);
        var lastText = xmlCompatible ? "a<&>\r\nb" : "a\0b";
        Add(result, UaBuiltInType.String, new[] { "中文/🙂/%;", null!, string.Empty, lastText },
            new[] { "中文/🙂/%;", null!, string.Empty, lastText },
            Opc.Ua.Variant.From, Opc.Ua.Variant.From, Opc.Ua.Variant.From);
        var times = new[] { DateTime.UnixEpoch, DateTime.UnixEpoch.AddTicks(1), DateTime.UnixEpoch.AddYears(50), DateTime.UnixEpoch.AddTicks(1234567) };
        Add(result, UaBuiltInType.DateTime, times, Array.ConvertAll(times, value => new Opc.Ua.DateTimeUtc(value)),
            Opc.Ua.Variant.From, Opc.Ua.Variant.From, Opc.Ua.Variant.From, UaVariant.FromDateTime);
        var identifiers = new[] { Guid.Parse("00112233-4455-6677-8899-aabbccddeeff"), Guid.Empty,
            Guid.Parse("ffeeddcc-bbaa-9988-7766-554433221100"), Guid.Parse("01234567-89ab-cdef-0123-456789abcdef") };
        Add(result, UaBuiltInType.Guid, identifiers, Array.ConvertAll(identifiers, value => new Opc.Ua.Uuid(value)),
            Opc.Ua.Variant.From, Opc.Ua.Variant.From, Opc.Ua.Variant.From);
        var bytes = new[] { new byte[] { byte.MinValue, byte.MaxValue, 1, 127 }, Array.Empty<byte>(), null!, new byte[] { 3, 2, 1 } };
        Add(result, UaBuiltInType.ByteString, bytes, Array.ConvertAll(bytes, value => value == null ? default : new Opc.Ua.ByteString(value)),
            Opc.Ua.Variant.From, Opc.Ua.Variant.From, Opc.Ua.Variant.From);
        var xml = new[] { XmlValue, null!, xmlCompatible ? "<empty xmlns=\"urn:TGateway.OpcUa:Benchmark\" />" : "<empty />",
            xmlCompatible ? "<value xmlns=\"urn:TGateway.OpcUa:Benchmark\">🙂</value>" : "<value>🙂</value>" };
        Add(result, UaBuiltInType.XmlElement, xml, Array.ConvertAll(xml, value => Opc.Ua.XmlElement.From(value)),
            Opc.Ua.Variant.From, Opc.Ua.Variant.From, Opc.Ua.Variant.From);
        var nodes = new[] { UaNodeIds.Server, new UaNodeId("Pump;中文", BusinessNamespaceIndex),
            new UaNodeId(identifiers[0], BusinessNamespaceIndex), new UaNodeId(new byte[] { 0, 1, byte.MaxValue }, BusinessNamespaceIndex) };
        var officialNodes = new[] { Opc.Ua.ObjectIds.Server, new Opc.Ua.NodeId("Pump;中文", BusinessNamespaceIndex),
            new Opc.Ua.NodeId(identifiers[0], BusinessNamespaceIndex),
            new Opc.Ua.NodeId(Opc.Ua.ByteString.From(0, 1, byte.MaxValue), BusinessNamespaceIndex) };
        Add(result, UaBuiltInType.NodeId, nodes, officialNodes, Opc.Ua.Variant.From, Opc.Ua.Variant.From, Opc.Ua.Variant.From);
        var expanded = new[] { new UaExpandedNodeId(UaNodeIds.Server, "urn:benchmark:remote", RemoteServerIndex),
            new UaExpandedNodeId(new UaNodeId("Pump;中文"), "urn:benchmark:remote", RemoteServerIndex),
            new UaExpandedNodeId(new UaNodeId(identifiers[0]), "urn:benchmark:remote", RemoteServerIndex),
            new UaExpandedNodeId(new UaNodeId(new byte[] { 0, 1, byte.MaxValue }), "urn:benchmark:remote", RemoteServerIndex) };
        var officialExpanded = Array.ConvertAll(officialNodes, value => new Opc.Ua.ExpandedNodeId(value, "urn:benchmark:remote", RemoteServerIndex));
        Add(result, UaBuiltInType.ExpandedNodeId, expanded, officialExpanded, Opc.Ua.Variant.From, Opc.Ua.Variant.From, Opc.Ua.Variant.From);
        var statuses = new[] { UaStatusCodes.Good, UaStatusCodes.Uncertain, UaStatusCodes.BadTypeMismatch, UaStatusCodes.BadNodeIdUnknown };
        Add(result, UaBuiltInType.StatusCode, statuses, Array.ConvertAll(statuses, value => new Opc.Ua.StatusCode(value)),
            Opc.Ua.Variant.From, Opc.Ua.Variant.From, Opc.Ua.Variant.From);
        var names = new[] { new UaQualifiedName(BusinessNamespaceIndex, "中文/🙂"), new UaQualifiedName(textCompatible ? (ushort)0 : BusinessNamespaceIndex, null),
            new UaQualifiedName(BusinessNamespaceIndex, string.Empty), new UaQualifiedName(0, "Standard") };
        Add(result, UaBuiltInType.QualifiedName, names, Array.ConvertAll(names, value => new Opc.Ua.QualifiedName(value.Name!, value.NamespaceIndex)),
            Opc.Ua.Variant.From, Opc.Ua.Variant.From, Opc.Ua.Variant.From);
        var texts = new[] { new UaLocalizedText("中文/🙂", "zh-CN"), new UaLocalizedText(null),
            new UaLocalizedText(null, "en-US"), new UaLocalizedText("English", "en-US") };
        Add(result, UaBuiltInType.LocalizedText, texts, Array.ConvertAll(texts, value => new Opc.Ua.LocalizedText(value.Locale!, value.Text!)),
            Opc.Ua.Variant.From, Opc.Ua.Variant.From, Opc.Ua.Variant.From);
        var binaryId = new UaNodeId("Vendor.Binary", BusinessNamespaceIndex);
        var xmlId = new UaNodeId("Vendor.Xml", BusinessNamespaceIndex);
        var extensions = new[] { new UaExtensionObject(binaryId, BinaryExtensionEncoding, new byte[] { 0, byte.MaxValue, 2, 1 }),
            default, new UaExtensionObject(binaryId, BinaryExtensionEncoding, Array.Empty<byte>()),
            new UaExtensionObject(xmlId, XmlExtensionEncoding, System.Text.Encoding.UTF8.GetBytes(XmlValue)) };
        var officialExtensions = new[] { new Opc.Ua.ExtensionObject(new Opc.Ua.NodeId("Vendor.Binary", BusinessNamespaceIndex), Opc.Ua.ByteString.From(0, byte.MaxValue, 2, 1)),
            default, new Opc.Ua.ExtensionObject(new Opc.Ua.NodeId("Vendor.Binary", BusinessNamespaceIndex), Opc.Ua.ByteString.Empty),
            new Opc.Ua.ExtensionObject(new Opc.Ua.NodeId("Vendor.Xml", BusinessNamespaceIndex), Opc.Ua.XmlElement.From(XmlValue)) };
        Add(result, UaBuiltInType.ExtensionObject, extensions, officialExtensions, Opc.Ua.Variant.From, Opc.Ua.Variant.From, Opc.Ua.Variant.From);
        var data = new[] { new UaDataValue(UaVariant.FromUInt64(ulong.MaxValue), UaStatusCodes.Uncertain, times[0], times[1], 123, 456),
            textCompatible ? new UaDataValue(UaVariant.FromInt32(0), UaStatusCodes.Good, times[2], times[3]) : new UaDataValue(null),
            new UaDataValue(UaVariant.FromDouble(double.NaN), UaStatusCodes.Good, textCompatible ? times[1] : null, textCompatible ? times[2] : null),
            new UaDataValue(new UaVariant(UaBuiltInType.String, "中文"), UaStatusCodes.BadTypeMismatch,
                textCompatible ? times[0] : null, textCompatible ? times[3] : null) };
        var officialData = new[] { new Opc.Ua.DataValue(Opc.Ua.Variant.From(ulong.MaxValue), Opc.Ua.StatusCodes.Uncertain,
                new Opc.Ua.DateTimeUtc(times[0]), new Opc.Ua.DateTimeUtc(times[1]), 123, 456),
            textCompatible ? new Opc.Ua.DataValue(Opc.Ua.Variant.From(0), Opc.Ua.StatusCodes.Good, new Opc.Ua.DateTimeUtc(times[2]), new Opc.Ua.DateTimeUtc(times[3])) : new Opc.Ua.DataValue(),
            new Opc.Ua.DataValue(Opc.Ua.Variant.From(double.NaN), Opc.Ua.StatusCodes.Good,
                textCompatible ? new Opc.Ua.DateTimeUtc(times[1]) : default, textCompatible ? new Opc.Ua.DateTimeUtc(times[2]) : default),
            new Opc.Ua.DataValue(Opc.Ua.Variant.From("中文"), Opc.Ua.StatusCodes.BadTypeMismatch,
                textCompatible ? new Opc.Ua.DateTimeUtc(times[0]) : default, textCompatible ? new Opc.Ua.DateTimeUtc(times[3]) : default) };
        Add(result, UaBuiltInType.DataValue, data, officialData, Opc.Ua.Variant.From, Opc.Ua.Variant.From, Opc.Ua.Variant.From);
        var variants = new[] { UaVariant.FromUInt64(ulong.MaxValue), new UaVariant(UaBuiltInType.String, "中文"),
            new UaVariant(UaBuiltInType.ByteString, bytes[0]), default };
        var officialVariants = new[] { Opc.Ua.Variant.From(ulong.MaxValue), Opc.Ua.Variant.From("中文"),
            Opc.Ua.Variant.From(Opc.Ua.ByteString.From(bytes[0])), default };
        AddArrays(result, UaBuiltInType.Variant, variants, officialVariants, Opc.Ua.Variant.From, Opc.Ua.Variant.From);
        return result;
    }

    /// <summary>
    /// 标量选择各类型明确的极值，数值使用生产源生成工厂避免预先装箱的非必要成本。
    /// </summary>
    private static void Add<TCandidate, TOfficial>(List<BuiltInBinaryInput> result, UaBuiltInType type,
        TCandidate[] candidate, TOfficial[] official, Func<TOfficial, Opc.Ua.Variant> scalar,
        Func<Opc.Ua.ArrayOf<TOfficial>, Opc.Ua.Variant> array, Func<Opc.Ua.MatrixOf<TOfficial>, Opc.Ua.Variant> matrix,
        Func<TCandidate, UaVariant>? candidateScalar = null)
    {
        var value = candidateScalar == null ? new UaVariant(type, candidate[0]) : candidateScalar(candidate[0]);
        result.Add(new BuiltInBinaryInput(type + ".Scalar", value, scalar(official[0])));
        AddArrays(result, type, candidate, official, array, matrix);
    }

    /// <summary>
    /// null、空和1/4/1024/16384项数组与二维矩阵分别配对，维度和正文都属于独占解码结果。
    /// </summary>
    private static void AddArrays<TCandidate, TOfficial>(List<BuiltInBinaryInput> result, UaBuiltInType type,
        TCandidate[] candidate, TOfficial[] official, Func<Opc.Ua.ArrayOf<TOfficial>, Opc.Ua.Variant> array,
        Func<Opc.Ua.MatrixOf<TOfficial>, Opc.Ua.Variant> matrix)
    {
        if (candidate.Length != 4 || official.Length != 4)
        {
            throw new InvalidOperationException("Built-in benchmark vectors must contain exactly four equivalent values.");
        }

        result.Add(new BuiltInBinaryInput(type + ".NullArray", new UaVariant(type, null, true), array(Opc.Ua.ArrayOf<TOfficial>.Null)));
        result.Add(new BuiltInBinaryInput(type + ".EmptyArray", new UaVariant(type, Array.Empty<TCandidate>(), true), array(Opc.Ua.ArrayOf<TOfficial>.Empty)));
        result.Add(new BuiltInBinaryInput(type + ".Array", new UaVariant(type, candidate, true), array(new Opc.Ua.ArrayOf<TOfficial>(official))));
        result.Add(new BuiltInBinaryInput(type + ".Matrix", new UaVariant(type, candidate, true, new[] { 2, 2 }),
            matrix(new Opc.Ua.ArrayOf<TOfficial>(official).ToMatrix(new[] { 2, 2 }))));
        foreach (var count in new[] { 1, 1024, 16384 })
        {
            var candidateValues = new TCandidate[count];
            var officialValues = new TOfficial[count];
            for (var index = 0; index < count; index++)
            {
                candidateValues[index] = candidate[index % candidate.Length];
                officialValues[index] = official[index % official.Length];
            }
            result.Add(new BuiltInBinaryInput(type + ".Array" + count,
                new UaVariant(type, candidateValues, true), array(new Opc.Ua.ArrayOf<TOfficial>(officialValues))));
            if (count == 1) continue;
            var side = count == 1024 ? 32 : 128;
            result.Add(new BuiltInBinaryInput(type + ".Matrix" + count,
                new UaVariant(type, candidateValues, true, new[] { side, side }),
                matrix(new Opc.Ua.ArrayOf<TOfficial>(officialValues).ToMatrix(new[] { side, side }))));
        }
    }
}
