using System;
using System.Buffers;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;

using TouchSocket.Core;

namespace TGateway.OpcUa.Tests;

/// <summary>本地化文本数组预留保留字段存在位、严格编码、顺序失败前缀和独占输出。</summary>
public sealed class BinaryLocalizedTextReservationTests
{
    /// <summary>四种存在位组合包含缺省、空正文、空语言标签以及双字段 Unicode 内容。</summary>
    private static UaLocalizedText[] CreateValues(int count)
    {
        var choices = new[] { new UaLocalizedText(null), new UaLocalizedText(string.Empty),
            new UaLocalizedText(null, string.Empty), new UaLocalizedText("字😀", "zh-CN") };
        var values = new UaLocalizedText[count];
        for (var index = 0; index < values.Length; index++) values[index] = choices[index % choices.Length];
        return values;
    }

    /// <summary>独立黄金字节核对空串存在位与 UTF-8 长度，不用被测标量编码构造期望值。</summary>
    [Test]
    public void PresenceBitsAndUtf8MatchGoldenBytes()
    {
        var values = CreateValues(32);
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        writer.WriteLocalizedTextArray(values);
        var group = Convert.FromHexString("000200000000010000000003050000007A682D434E07000000E5AD97F09F9880");
        var expected = new byte[sizeof(int) + 8 * group.Length];
        expected[0] = (byte)values.Length;
        Assert.That(group, Has.Length.EqualTo(32));
        for (var index = 0; index < 8; index++) group.CopyTo(expected, sizeof(int) + index * group.Length);
        Assert.That(output.WrittenSpan.ToArray(), Is.EqualTo(expected));
    }

    /// <summary>覆盖预留阈值两侧及大数组和矩阵，修改原输入后仍取得每项原值与维度。</summary>
    [TestCase(-1, false)]
    [TestCase(0, false)]
    [TestCase(1, false)]
    [TestCase(31, false)]
    [TestCase(32, false)]
    [TestCase(64, false)]
    [TestCase(1024, false)]
    [TestCase(1024, true)]
    [TestCase(16384, true)]
    public void ValuesShapesAndOutputOwnershipArePreserved(int count, bool matrix)
    {
        var values = count < 0 ? null : CreateValues(count);
        var expected = values == null ? null : (UaLocalizedText[])values.Clone();
        var dimensions = matrix ? new[] { count / 32, 32 } : null;
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        writer.WriteVariant(new UaVariant(UaBuiltInType.LocalizedText, values, true, dimensions));
        if (values != null) Array.Fill(values, new UaLocalizedText("changed", "en-US"));
        var reader = new UaBinaryReader(output.WrittenSpan);
        var result = reader.ReadVariant();
        reader.EnsureEnd();
        Assert.That(result.Type, Is.EqualTo(UaBuiltInType.LocalizedText));
        Assert.That(result.IsArray, Is.True);
        Assert.That(result.Dimensions, Is.EqualTo(dimensions));
        Assert.That(result.Value, Is.EqualTo(expected));
    }

    /// <summary>标准注册服务模型的真实生成字段保留数组后的类型、URL 和在线状态。</summary>
    [Test]
    public void GeneratedRegistrationPreservesFollowingFields()
    {
        var model = new RegisteredServer
        {
            ServerUri = "urn:localized:server",
            ProductUri = "urn:localized:product",
            ServerNames = CreateValues(64),
            ServerType = ApplicationType.ClientAndServer,
            GatewayServerUri = "urn:localized:gateway",
            DiscoveryUrls = new[] { "opc.tcp://localhost:4840/localized" },
            SemaphoreFilePath = "online.marker",
            IsOnline = true
        };
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        model.Encode(ref writer);
        var reader = new UaBinaryReader(output.WrittenSpan);
        var decoded = UaProtocolCodec.ReadRegisteredServer(ref reader);
        reader.EnsureEnd();
        Assert.That(decoded.ServerUri, Is.EqualTo(model.ServerUri));
        Assert.That(decoded.ProductUri, Is.EqualTo(model.ProductUri));
        Assert.That(decoded.ServerNames, Is.EqualTo(model.ServerNames));
        Assert.That(decoded.ServerType, Is.EqualTo(model.ServerType));
        Assert.That(decoded.GatewayServerUri, Is.EqualTo(model.GatewayServerUri));
        Assert.That(decoded.DiscoveryUrls, Is.EqualTo(model.DiscoveryUrls));
        Assert.That(decoded.SemaphoreFilePath, Is.EqualTo(model.SemaphoreFilePath));
        Assert.That(decoded.IsOnline, Is.True);
    }

    /// <summary>语言标签和正文分别触发超长或非法代理项，消息和数组预算继续保留原失败边界。</summary>
    [TestCase("locale-field")]
    [TestCase("text-field")]
    [TestCase("locale-utf8")]
    [TestCase("text-utf8")]
    [TestCase("message")]
    [TestCase("array")]
    public void FailuresKeepSequentialPrefix(string scenario)
    {
        var values = CreateValues(64);
        if (scenario == "locale-field") values[40] = new UaLocalizedText("valid", new string('x', 33));
        if (scenario == "text-field") values[40] = new UaLocalizedText(new string('x', 33), "zh-CN");
        if (scenario == "locale-utf8") values[40] = new UaLocalizedText("valid", "\ud800");
        if (scenario == "text-utf8") values[40] = new UaLocalizedText("\ud800", "zh-CN");
        var limits = new UaEncodingLimits(scenario == "message" ? 129 : 4096, 32,
            scenario == "array" ? 32 : UaEncodingLimits.Default.MaxArrayLength);
        var first = new ArrayBufferWriter<byte>();
        var second = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(first, limits);
        var sequential = new UaBinaryWriter(second, limits);
        Exception? error = null;
        Exception? expectedError = null;
        try { writer.WriteLocalizedTextArray(values); }
        catch (Exception failure) { error = failure; }
        try
        {
            sequential.WriteArrayLength(values.Length);
            foreach (var value in values) sequential.WriteLocalizedText(value);
        }
        catch (Exception failure) { expectedError = failure; }
        Assert.That(error, Is.Not.Null);
        Assert.That(error!.GetType(), Is.EqualTo(expectedError!.GetType()));
        if (error is UaException protocol && expectedError is UaException expectedProtocol)
            Assert.That(protocol.StatusCode, Is.EqualTo(expectedProtocol.StatusCode));
        Assert.That(first.WrittenSpan.ToArray(), Is.EqualTo(second.WrittenSpan.ToArray()));
        Assert.That(writer.WrittenCount, Is.EqualTo(sequential.WrittenCount));
    }

    /// <summary>外部固定缓冲耗尽时仍在原标量位置失败，不提前申请整个数组容量。</summary>
    [Test]
    public void FixedBufferKeepsSequentialFailurePosition()
    {
        var values = CreateValues(64);
        using var first = new ByteBlock(new byte[129]);
        using var second = new ByteBlock(new byte[129]);
        first.Reset();
        second.Reset();
        var writer = new UaBinaryWriter(first);
        var sequential = new UaBinaryWriter(second);
        Exception? error = null;
        Exception? expectedError = null;
        try { writer.WriteLocalizedTextArray(values); }
        catch (Exception failure) { error = failure; }
        try
        {
            sequential.WriteArrayLength(values.Length);
            foreach (var value in values) sequential.WriteLocalizedText(value);
        }
        catch (Exception failure) { expectedError = failure; }
        Assert.That(error, Is.TypeOf<NotSupportedException>());
        Assert.That(expectedError, Is.TypeOf<NotSupportedException>());
        Assert.That(first.Span.ToArray(), Is.EqualTo(second.Span.ToArray()));
        Assert.That(writer.WrittenCount, Is.EqualTo(sequential.WrittenCount));
    }

    /// <summary>每次请求都会更换区段的输出器保持原有逐字段申请，不依赖未提交区域继续有效。</summary>
    [Test]
    public void SegmentedOutputKeepsOwnershipContract()
    {
        var values = CreateValues(64);
        using var first = new SegmentedByteWriter();
        using var second = new SegmentedByteWriter();
        var writer = new UaBinaryWriter(first);
        var sequential = new UaBinaryWriter(second);
        writer.WriteLocalizedTextArray(values);
        sequential.WriteArrayLength(values.Length);
        foreach (var value in values) sequential.WriteLocalizedText(value);
        Assert.That(first.ToArray(), Is.EqualTo(second.ToArray()));
    }
}
