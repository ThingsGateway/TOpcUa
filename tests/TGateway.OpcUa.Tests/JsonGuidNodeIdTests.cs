using System;
using System.Runtime.CompilerServices;
using System.Text;

using NUnit.Framework;

namespace TGateway.OpcUa.Tests;

/// <summary>验证 JSON 节点的近期 GUID 复用、完整身份、输入所有权及重复值的格式校验。</summary>
public sealed class JsonGuidNodeIdTests
{
    /// <summary>两种本地命名空间与远程服务器用于区分 GUID 正文和完整节点身份。</summary>
    private static readonly UaTextEncodingContext Context = new(
        new[] { UaBinarySchema.UaNamespaceUri, "urn:guid:local" }, new[] { "urn:local", "urn:remote" });

    /// <summary>常见重复数组只保留最终数组和两个近期 GUID，普通及扩展节点使用相同分配预算。</summary>
    [TestCase(false, "Repeated")]
    [TestCase(false, "Alternating")]
    [TestCase(false, "Namespace")]
    [TestCase(false, "Empty")]
    [TestCase(true, "Repeated")]
    [TestCase(true, "Alternating")]
    [TestCase(true, "Namespace")]
    [TestCase(true, "Empty")]
    [NonParallelizable]
    public void RepeatedGuidArraysAllocateOnlyOwnedResults(bool expanded, string shape)
    {
        const int count = 4096;
        var first = new UaNodeId(shape == "Empty" ? Guid.Empty : Guid.Parse("00112233-4455-6677-8899-aabbccddeeff"), 1);
        var second = shape switch
        {
            "Alternating" => new UaNodeId(Guid.Parse("ffeeddcc-bbaa-9988-7766-554433221100")),
            "Namespace" => new UaNodeId(first.GuidIdentifier),
            _ => first
        };
        var nodes = new UaNodeId[count];
        var expandedNodes = new UaExpandedNodeId[count];
        for (var index = 0; index < count; index++)
        {
            nodes[index] = index % 2 == 0 ? first : second;
            expandedNodes[index] = new UaExpandedNodeId(nodes[index], ServerIndex: (uint)(index % 2));
        }
        var expected = new UaVariant(expanded ? UaBuiltInType.ExpandedNodeId : UaBuiltInType.NodeId,
            expanded ? (object)expandedNodes : nodes, true);
        var wire = UaJsonEncoding.EncodeVariant(expected, Context,
            options: UaJsonEncodingOptions.Compact with { ForceNamespaceUri = false });
        _ = UaJsonEncoding.DecodeVariant(wire, Context);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var actual = UaJsonEncoding.DecodeVariant(wire, Context);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Array.Clear(wire);
        Assert.That(actual.Type, Is.EqualTo(expected.Type));
        Assert.That(actual.IsArray, Is.True);
        Assert.That(actual.Value, Is.EqualTo(expected.Value));
        var elementBytes = expanded ? Unsafe.SizeOf<UaExpandedNodeId>() : Unsafe.SizeOf<UaNodeId>();
        Assert.That(allocated, Is.LessThanOrEqualTo(count * (long)elementBytes + 4096),
            $"JSON GUID array decoding allocated {allocated} bytes.");
    }

    /// <summary>超过近期容量的唯一 GUID、命名空间和服务器必须逐项保真，返回值不借用输入。</summary>
    [Test]
    public void UniqueExpandedGuidsPreserveIdentityAfterEviction()
    {
        var expected = new UaExpandedNodeId[257];
        for (var index = 0; index < expected.Length; index++)
            expected[index] = new UaExpandedNodeId(new UaNodeId(new Guid(index, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10),
                (ushort)(index % 2)), ServerIndex: (uint)(index % 3));
        var wire = UaJsonEncoding.EncodeVariant(new UaVariant(UaBuiltInType.ExpandedNodeId, expected, true), Context);
        var actual = UaJsonEncoding.DecodeVariant(wire, Context);
        Array.Clear(wire);
        Assert.That(actual.Value, Is.EqualTo(expected));
    }

    /// <summary>URI 映射、大小写及 JSON 转义仍完整解析，缓存命中不能覆盖服务器或命名空间。</summary>
    [Test]
    public void EscapedGuidTextKeepsItsCompleteIdentity()
    {
        var wire = Encoding.UTF8.GetBytes("[\"ns=1;g=00112233-4455-6677-8899-aabbccddeeff\","
            + "\"svr=1;nsu=urn:guid:local;g=00112233\\u002d4455-6677-8899-AABBCCDDEEFF\","
            + "\"svr=2;nsu=urn:guid:remote;g=00112233-4455-6677-8899-aabbccddeeff\"]");
        var reader = new UaJsonReader(wire, Context);
        Assert.That(reader.ReadArrayLength(0), Is.EqualTo(3));
        var first = reader.ReadExpandedNodeId();
        var second = reader.ReadExpandedNodeId();
        var third = reader.ReadExpandedNodeId();
        reader.EndArray();
        reader.EnsureEnd();
        Assert.That(second, Is.EqualTo(new UaExpandedNodeId(first.NodeId, ServerIndex: 1)));
        Assert.That(third, Is.EqualTo(new UaExpandedNodeId(new UaNodeId(first.NodeId.GuidIdentifier), "urn:guid:remote", 2)));
    }

    /// <summary>即使最近读到同一 GUID，截断、非法尾部与错误本地命名空间仍报告解码失败。</summary>
    [TestCase("ns=1;g=00112233-4455-6677-8899-aabbccddeef")]
    [TestCase("ns=1;g=00112233-4455-6677-8899-aabbccddeeff!")]
    [TestCase("ns=2;g=00112233-4455-6677-8899-aabbccddeeff")]
    public void RecentGuidDoesNotBypassValidation(string invalid)
    {
        var wire = Encoding.UTF8.GetBytes("[\"ns=1;g=00112233-4455-6677-8899-aabbccddeeff\",\"" + invalid + "\"]");
        var reader = new UaJsonReader(wire, Context);
        Assert.That(reader.ReadArrayLength(0), Is.EqualTo(2));
        _ = reader.ReadNodeId();
        uint? status = null;
        try { _ = reader.ReadNodeId(); }
        catch (UaException exception) { status = exception.StatusCode; }
        Assert.That(status, Is.EqualTo(UaStatusCodes.BadDecodingError));
    }
}
