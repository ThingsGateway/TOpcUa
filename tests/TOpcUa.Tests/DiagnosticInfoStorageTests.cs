using System;
using System.Buffers;

using NUnit.Framework;

namespace TOpcUa.Tests;

/// <summary>诊断数值共享存在位后仍逐字段保留边界值、线编码与独立对象所有权。</summary>
public sealed class DiagnosticInfoStorageTests
{
    /// <summary>每种存在组合包含符号位、整数边界和明确存在的 Good，避免把数值当成缺失哨兵。</summary>
    [Test]
    public void EveryNumericPresenceCombinationPreservesWireAndValues()
    {
        const int combinations = 1 << 5;
        for (var flags = 0; flags < combinations; flags++)
        {
            var expected = new UaDiagnosticInfo
            {
                SymbolicId = (flags & 1) != 0 ? int.MinValue : null,
                NamespaceUri = (flags & 2) != 0 ? int.MaxValue : null,
                LocalizedText = (flags & 4) != 0 ? -1 : null,
                Locale = (flags & 8) != 0 ? 0 : null,
                InnerStatusCode = (flags & 16) != 0 ? UaStatusCodes.Good : null,
                AdditionalInfo = "诊断😀"
            };
            var bytes = Encode(expected);
            var reader = new UaBinaryReader(bytes);
            var actual = reader.ReadDiagnosticInfo();
            reader.EnsureEnd();
            Assert.That(actual, Is.Not.Null, $"Presence combination {flags} lost the diagnostic.");
            Assert.That(actual!.SymbolicId, Is.EqualTo(expected.SymbolicId));
            Assert.That(actual.NamespaceUri, Is.EqualTo(expected.NamespaceUri));
            Assert.That(actual.LocalizedText, Is.EqualTo(expected.LocalizedText));
            Assert.That(actual.Locale, Is.EqualTo(expected.Locale));
            Assert.That(actual.InnerStatusCode, Is.EqualTo(expected.InnerStatusCode));
            Assert.That(actual.AdditionalInfo, Is.EqualTo(expected.AdditionalInfo));
            Assert.That(Encode(actual), Is.EqualTo(bytes));
        }
    }

    /// <summary>全部状态位和嵌套诊断独立保留，原始输入失效后仍可重新编码相同正文。</summary>
    [Test]
    public void NestedDiagnosticsOwnTheirTextAndKeepFullStatusBits()
    {
        var expected = new UaDiagnosticInfo
        {
            SymbolicId = 0,
            InnerStatusCode = uint.MaxValue,
            InnerDiagnosticInfo = new UaDiagnosticInfo { NamespaceUri = -1, AdditionalInfo = "inner 中文" }
        };
        var bytes = Encode(expected);
        var reader = new UaBinaryReader(bytes);
        var actual = reader.ReadDiagnosticInfo();
        reader.EnsureEnd();
        Array.Clear(bytes);
        Assert.That(actual!.SymbolicId, Is.EqualTo(0));
        Assert.That(actual.InnerStatusCode, Is.EqualTo(uint.MaxValue));
        Assert.That(actual.InnerDiagnosticInfo!.NamespaceUri, Is.EqualTo(-1));
        Assert.That(actual.InnerDiagnosticInfo.AdditionalInfo, Is.EqualTo("inner 中文"));
        Assert.That(actual.InnerDiagnosticInfo, Is.Not.SameAs(expected.InnerDiagnosticInfo));
        Assert.That(Encode(actual), Is.EqualTo(Encode(expected)));
    }

    /// <summary>批量解码需分配独立诊断对象，但存在位不能再为每个数值字段重复占位。</summary>
    [Test]
    [NonParallelizable]
    public void DecodingStaysWithinCompactObjectAllocationBudget()
    {
        const int count = 4096;
        const long allocationBudget = count * 56L + 4096;
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        var source = new UaDiagnosticInfo
        {
            SymbolicId = int.MinValue,
            NamespaceUri = int.MaxValue,
            LocalizedText = -1,
            Locale = 0,
            InnerStatusCode = uint.MaxValue
        };
        for (var index = 0; index < count; index++) writer.WriteDiagnosticInfo(source);
        var bytes = output.WrittenSpan.ToArray();
        _ = DecodeSum(bytes, count);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var sum = DecodeSum(bytes, count);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(sum, Is.EqualTo(count * (long)uint.MaxValue));
        Assert.That(allocated, Is.LessThanOrEqualTo(allocationBudget), $"Diagnostic decoding allocated {allocated} bytes.");
    }

    /// <summary>通过正式 Binary 编码入口构造完整诊断正文。</summary>
    private static byte[] Encode(UaDiagnosticInfo value)
    {
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        writer.WriteDiagnosticInfo(value);
        return output.WrittenSpan.ToArray();
    }

    /// <summary>消费完整诊断值并校验输入结束，避免分配预算只覆盖未使用的对象。</summary>
    private static long DecodeSum(byte[] bytes, int count)
    {
        var reader = new UaBinaryReader(bytes);
        long sum = 0;
        for (var index = 0; index < count; index++)
        {
            var value = reader.ReadDiagnosticInfo()!;
            if (value.SymbolicId != int.MinValue || value.NamespaceUri != int.MaxValue
                || value.LocalizedText != -1 || value.Locale != 0 || value.InnerDiagnosticInfo != null)
                throw new InvalidOperationException("Diagnostic decoding changed a numeric field.");
            sum += value.InnerStatusCode!.Value;
        }
        reader.EnsureEnd();
        return sum;
    }
}
