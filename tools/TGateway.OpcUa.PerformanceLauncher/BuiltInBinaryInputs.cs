using System;
using System.Collections.Generic;
using System.Text;

namespace TGateway.OpcUa.PerformanceLauncher;

/// <summary>为原内置值目录构造本库输入，数组、矩阵、空值和边界数据保持各自身份。</summary>
internal static class BuiltInBinaryInputs
{
    /// <summary>业务节点位于第一个应用命名空间。</summary>
    private const ushort BusinessNamespaceIndex = 1;

    /// <summary>远程节点指向第四项服务器 URI。</summary>
    private const uint RemoteServerIndex = 3;

    /// <summary>扩展对象的 Binary 正文标记来自 UA 线格式。</summary>
    private const byte BinaryExtensionEncoding = 1;

    /// <summary>扩展对象的 XML 正文标记来自 UA 线格式。</summary>
    private const byte XmlExtensionEncoding = 2;

    /// <summary>XML 正文同时覆盖命名空间和多字节字符。</summary>
    private const string XmlValue = "<v xmlns=\"urn:TGateway.OpcUa:Benchmark\">中文</v>";

    /// <summary>按原目录顺序构造全部内置类型，文本模式保留其合法字符及时间输入。</summary>
    internal static IEnumerable<BuiltInBinaryInput> Create(bool xmlCompatible = false, bool textCompatible = false)
    {
        var result = new List<BuiltInBinaryInput> { new("Null.Scalar", default) };
        Add(result, UaBuiltInType.Boolean, new[] { true, false, true, false }, UaVariant.FromBoolean);
        Add(result, UaBuiltInType.SByte, new[] { sbyte.MinValue, sbyte.MaxValue, (sbyte)0, (sbyte)-1 }, UaVariant.FromSByte);
        Add(result, UaBuiltInType.Byte, new[] { byte.MaxValue, byte.MinValue, (byte)1, (byte)127 }, UaVariant.FromByte);
        Add(result, UaBuiltInType.Int16, new[] { short.MinValue, short.MaxValue, (short)0, (short)-1 }, UaVariant.FromInt16);
        Add(result, UaBuiltInType.UInt16, new[] { ushort.MaxValue, ushort.MinValue, (ushort)1, (ushort)32768 }, UaVariant.FromUInt16);
        Add(result, UaBuiltInType.Int32, new[] { int.MinValue, int.MaxValue, 0, -1 }, UaVariant.FromInt32);
        Add(result, UaBuiltInType.UInt32, new[] { uint.MaxValue, uint.MinValue, 1U, 1U << 31 }, UaVariant.FromUInt32);
        Add(result, UaBuiltInType.Int64, new[] { long.MinValue, long.MaxValue, 0L, -1L }, UaVariant.FromInt64);
        Add(result, UaBuiltInType.UInt64, new[] { ulong.MaxValue, ulong.MinValue, 1UL, 1UL << 63 }, UaVariant.FromUInt64);
        Add(result, UaBuiltInType.Float, new[] { float.NaN, float.NegativeInfinity, float.PositiveInfinity, -0.0F }, UaVariant.FromFloat);
        Add(result, UaBuiltInType.Double, new[] { double.NaN, double.NegativeInfinity, double.PositiveInfinity, -0.0 }, UaVariant.FromDouble);
        Add(result, UaBuiltInType.String, new[] { "中文/🙂/%;", null!, string.Empty, xmlCompatible ? "a<&>\r\nb" : "a\0b" });
        var times = new[] { DateTime.UnixEpoch, DateTime.UnixEpoch.AddTicks(1), DateTime.UnixEpoch.AddYears(50), DateTime.UnixEpoch.AddTicks(1234567) };
        Add(result, UaBuiltInType.DateTime, times, UaVariant.FromDateTime);
        var identifiers = new[] { Guid.Parse("00112233-4455-6677-8899-aabbccddeeff"), Guid.Empty,
            Guid.Parse("ffeeddcc-bbaa-9988-7766-554433221100"), Guid.Parse("01234567-89ab-cdef-0123-456789abcdef") };
        Add(result, UaBuiltInType.Guid, identifiers);
        var bytes = new[] { new byte[] { byte.MinValue, byte.MaxValue, 1, 127 }, Array.Empty<byte>(), null!, new byte[] { 3, 2, 1 } };
        Add(result, UaBuiltInType.ByteString, bytes);
        Add(result, UaBuiltInType.XmlElement, new[] { XmlValue, null!, xmlCompatible ? "<empty xmlns=\"urn:TGateway.OpcUa:Benchmark\" />" : "<empty />",
            xmlCompatible ? "<value xmlns=\"urn:TGateway.OpcUa:Benchmark\">🙂</value>" : "<value>🙂</value>" });
        Add(result, UaBuiltInType.NodeId, new[] { UaNodeIds.Server, new UaNodeId("Pump;中文", BusinessNamespaceIndex),
            new UaNodeId(identifiers[0], BusinessNamespaceIndex), new UaNodeId(new byte[] { 0, 1, byte.MaxValue }, BusinessNamespaceIndex) });
        Add(result, UaBuiltInType.ExpandedNodeId, new[] { new UaExpandedNodeId(UaNodeIds.Server, "urn:benchmark:remote", RemoteServerIndex),
            new UaExpandedNodeId(new UaNodeId("Pump;中文"), "urn:benchmark:remote", RemoteServerIndex),
            new UaExpandedNodeId(new UaNodeId(identifiers[0]), "urn:benchmark:remote", RemoteServerIndex),
            new UaExpandedNodeId(new UaNodeId(new byte[] { 0, 1, byte.MaxValue }), "urn:benchmark:remote", RemoteServerIndex) });
        Add(result, UaBuiltInType.StatusCode, new[] { UaStatusCodes.Good, UaStatusCodes.Uncertain, UaStatusCodes.BadTypeMismatch, UaStatusCodes.BadNodeIdUnknown });
        Add(result, UaBuiltInType.QualifiedName, new[] { new UaQualifiedName(BusinessNamespaceIndex, "中文/🙂"),
            new UaQualifiedName(textCompatible ? (ushort)0 : BusinessNamespaceIndex, null),
            new UaQualifiedName(BusinessNamespaceIndex, string.Empty), new UaQualifiedName(0, "Standard") });
        Add(result, UaBuiltInType.LocalizedText, new[] { new UaLocalizedText("中文/🙂", "zh-CN"), new UaLocalizedText(null),
            new UaLocalizedText(null, "en-US"), new UaLocalizedText("English", "en-US") });
        var binaryId = new UaNodeId("Vendor.Binary", BusinessNamespaceIndex);
        var xmlId = new UaNodeId("Vendor.Xml", BusinessNamespaceIndex);
        Add(result, UaBuiltInType.ExtensionObject, new[] { new UaExtensionObject(binaryId, BinaryExtensionEncoding, new byte[] { 0, byte.MaxValue, 2, 1 }),
            default, new UaExtensionObject(binaryId, BinaryExtensionEncoding, Array.Empty<byte>()),
            new UaExtensionObject(xmlId, XmlExtensionEncoding, Encoding.UTF8.GetBytes(XmlValue)) });
        Add(result, UaBuiltInType.DataValue, new[] { new UaDataValue(UaVariant.FromUInt64(ulong.MaxValue), UaStatusCodes.Uncertain, times[0], times[1], 123, 456),
            textCompatible ? new UaDataValue(UaVariant.FromInt32(0), UaStatusCodes.Good, times[2], times[3]) : new UaDataValue(null),
            new UaDataValue(UaVariant.FromDouble(double.NaN), UaStatusCodes.Good, textCompatible ? times[1] : null, textCompatible ? times[2] : null),
            new UaDataValue(new UaVariant(UaBuiltInType.String, "中文"), UaStatusCodes.BadTypeMismatch,
                textCompatible ? times[0] : null, textCompatible ? times[3] : null) });
        AddArrays(result, UaBuiltInType.Variant, new[] { UaVariant.FromUInt64(ulong.MaxValue), new UaVariant(UaBuiltInType.String, "中文"),
            new UaVariant(UaBuiltInType.ByteString, bytes[0]), default });
        return result;
    }

    /// <summary>标量优先使用生产工厂，避免数值在准备阶段出现不同的载体语义。</summary>
    private static void Add<T>(List<BuiltInBinaryInput> result, UaBuiltInType type, T[] values, Func<T, UaVariant>? scalar = null)
    {
        result.Add(new BuiltInBinaryInput(type + ".Scalar", scalar == null ? new UaVariant(type, values[0]) : scalar(values[0])));
        AddArrays(result, type, values);
    }

    /// <summary>每个向量展开为空、四值、1/1024/16384 项数组与合法二维矩阵，保持原负载规模。</summary>
    private static void AddArrays<T>(List<BuiltInBinaryInput> result, UaBuiltInType type, T[] values)
    {
        result.Add(new BuiltInBinaryInput(type + ".NullArray", new UaVariant(type, null, true)));
        result.Add(new BuiltInBinaryInput(type + ".EmptyArray", new UaVariant(type, Array.Empty<T>(), true)));
        result.Add(new BuiltInBinaryInput(type + ".Array", new UaVariant(type, values, true)));
        result.Add(new BuiltInBinaryInput(type + ".Matrix", new UaVariant(type, values, true, new[] { 2, 2 })));
        foreach (var count in new[] { 1, 1024, 16384 })
        {
            var array = new T[count];
            for (var index = 0; index < count; index++) array[index] = values[index % values.Length];
            result.Add(new BuiltInBinaryInput(type + ".Array" + count, new UaVariant(type, array, true)));
            if (count == 1) continue;
            var side = count == 1024 ? 32 : 128;
            result.Add(new BuiltInBinaryInput(type + ".Matrix" + count, new UaVariant(type, array, true, new[] { side, side })));
        }
    }
}
