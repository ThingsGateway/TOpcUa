using System;
using System.Buffers;
using System.Linq;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;

using TouchSocket.Core;

namespace TGateway.OpcUa.Tests;

/// <summary>嵌套模型配额必须保留 DataValue 已提交的完整字段，并恢复外层可用预算。</summary>
public sealed class NestedDataValueQuotaTests
{
    /// <summary>测试将日期设为协议纪元后的相邻 tick，黄金字节无需依赖时区转换。</summary>
    private static readonly DateTime Epoch = new(1601, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>外层留出后继正文空间，便于检查嵌套失败后的预算恢复。</summary>
    private const int OuterMessageBudget = 128;

    /// <summary>逐字节收紧正文预算，覆盖有值/无值及直接/临时正文两条生产路径。</summary>
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public void NestedBodyLimitKeepsCompleteFieldPrefix(bool externalBuffer, bool hasValue)
    {
        var value = new UaDataValue(hasValue ? UaVariant.FromInt32(int.MaxValue) : null,
            UaStatusCodes.Uncertain, Epoch.AddTicks(1), Epoch.AddTicks(2), 1, 2);
        var model = new HistoryData { DataValues = new[] { value } };
        var body = Convert.FromHexString(hasValue
            ? "010000003F06FFFFFF7F000000400100000000000000010002000000000000000200"
            : "010000003E000000400100000000000000010002000000000000000200");
        var boundaries = hasValue ? new[] { 4, 5, 6, 10, 14, 22, 24, 32, 34 } : new[] { 4, 5, 9, 17, 19, 27, 29 };
        for (var budget = UaEncodingLimits.MinimumMessageLength; budget <= body.Length; budget++)
        {
            using var direct = new ByteBlock(256);
            var external = new ArrayBufferWriter<byte>();
            var writer = new UaBinaryWriter(externalBuffer ? external : direct,
                new UaEncodingLimits(OuterMessageBudget, budget));
            UaException? failure = null;
            try
            {
                writer.WriteExtensionObject(UaExtensionObject.FromModel(model));
            }
            catch (UaException error)
            {
                failure = error;
            }

            var succeeded = budget == body.Length;
            var expected = new ArrayBufferWriter<byte>();
            var prefix = new UaBinaryWriter(expected);
            prefix.WriteNodeId(new UaNodeId(model.BinaryEncodingId));
            prefix.WriteByte((byte)UaExtensionObjectEncodings.Binary);
            if (!externalBuffer || succeeded)
            {
                prefix.WriteInt32(succeeded ? body.Length : 0);
                prefix.WriteRaw(body.AsSpan(0, succeeded ? body.Length : boundaries.Last(offset => offset <= budget)));
            }
            var actual = externalBuffer ? external.WrittenMemory : direct.Memory;
            Assert.That(failure?.StatusCode, Is.EqualTo(succeeded ? (uint?)null : UaStatusCodes.BadEncodingLimitsExceeded), $"budget {budget}");
            Assert.That(actual.ToArray(), Is.EqualTo(expected.WrittenSpan.ToArray()), $"budget {budget}");
            Assert.That(writer.WrittenCount, Is.EqualTo(expected.WrittenCount), $"budget {budget}");
            writer.WriteRaw(new byte[64]);
            Assert.That(writer.WrittenCount, Is.EqualTo(expected.WrittenCount + 64), $"outer budget {budget}");
        }
    }
}
