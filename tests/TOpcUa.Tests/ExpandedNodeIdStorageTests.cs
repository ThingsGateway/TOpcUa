using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

using NUnit.Framework;

namespace TOpcUa.Tests;

/// <summary>扩展身份内联保存各字段，保留值语义、完整边界及节点标识所有权。</summary>
public sealed class ExpandedNodeIdStorageTests
{
    /// <summary>远端数值身份不创建附加对象，线上索引不能额外消耗消息的堆分配预算。</summary>
    [Test]
    public void NumericRemoteIdentityUsesInlineStorage()
    {
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        var value = new UaExpandedNodeId(UaNodeIds.ObjectsFolder, ServerIndex: uint.MaxValue);
        writer.WriteExpandedNodeId(value);
        writer.WriteExpandedNodeId(value);
        var reader = new UaBinaryReader(output.WrittenSpan, new UaEncodingLimits(
            maxMessageLength: output.WrittenCount, maxByteStringLength: 0));
        reader.ClaimAllocation(output.WrittenCount);
        Assert.That(reader.ReadExpandedNodeId(), Is.EqualTo(value));
        Assert.That(reader.ReadExpandedNodeId(), Is.EqualTo(value));
        reader.EnsureEnd();
    }

    /// <summary>JSON 本地及远端身份均计入完整文本成本，少一字节必须拒绝。</summary>
    [TestCase("i=4294967295", null, 0u)]
    [TestCase("svr=4294967295;i=4294967295", null, uint.MaxValue)]
    [TestCase("nsu=urn:remote;i=4294967295", "urn:remote", 0u)]
    [TestCase("svr=4294967295;nsu=urn:remote;i=4294967295", "urn:remote", uint.MaxValue)]
    public void JsonIdentityStorageRespectsExactBudget(string identity, string? expectedUri, uint expectedServer)
    {
        const int messageBudget = 4096;
        var input = Encoding.UTF8.GetBytes("\"" + identity + "\"");
        var cost = identity.Length * sizeof(char);
        for (var remaining = cost - 1; remaining <= cost; remaining++)
        {
            var reader = new UaJsonReader(input, limits: new UaEncodingLimits(messageBudget, messageBudget));
            reader.ClaimAllocation(messageBudget - remaining);
            uint? failure = null;
            try
            {
                var value = reader.ReadExpandedNodeId();
                reader.EnsureEnd();
                Assert.That(value.NodeId.NumericIdentifier, Is.EqualTo(uint.MaxValue));
                Assert.That(value.NodeId.NamespaceIndex, Is.Zero);
                Assert.That(value.NamespaceUri, Is.EqualTo(expectedUri));
                Assert.That(value.ServerIndex, Is.EqualTo(expectedServer));
            }
            catch (UaException exception)
            {
                failure = exception.StatusCode;
            }
            Assert.That(failure, Is.EqualTo(remaining < cost ? UaStatusCodes.BadEncodingLimitsExceeded : (uint?)null));
        }
    }

    /// <summary>XML 文本与首层作用域共享预算，临界通过后仍必须完整消费全部身份字段。</summary>
    [TestCase("i=4294967295", null, 0u)]
    [TestCase("svr=4294967295;i=4294967295", null, uint.MaxValue)]
    [TestCase("nsu=urn:remote;i=4294967295", "urn:remote", 0u)]
    [TestCase("svr=4294967295;nsu=urn:remote;i=4294967295", "urn:remote", uint.MaxValue)]
    public void XmlIdentityStorageRespectsExactBudget(string identity, string? expectedUri, uint expectedServer)
    {
        const int messageBudget = 4096, firstScopeStorage = 56, textHeaderBytes = 24;
        var input = Encoding.UTF8.GetBytes("<Node xmlns=\"" + UaXmlNames.TypesNamespace
            + "\"><Identifier>" + identity + "</Identifier></Node>");
        var cost = firstScopeStorage + textHeaderBytes + identity.Length * sizeof(char);
        for (var remaining = cost - 1; remaining <= cost; remaining++)
        {
            using var reader = new UaXmlReader(input, limits: new UaEncodingLimits(messageBudget, messageBudget));
            reader.ClaimAllocation(messageBudget - remaining);
            if (remaining < cost)
                Assert.That(Assert.Throws<UaException>(() => reader.ReadExpandedNodeId("Node"))!.StatusCode,
                    Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
            else
            {
                var value = reader.ReadExpandedNodeId("Node");
                reader.EnsureEnd();
                Assert.That(value.NodeId.NumericIdentifier, Is.EqualTo(uint.MaxValue));
                Assert.That(value.NodeId.NamespaceIndex, Is.Zero);
                Assert.That(value.NamespaceUri, Is.EqualTo(expectedUri));
                Assert.That(value.ServerIndex, Is.EqualTo(expectedServer));
            }
        }
    }

    /// <summary>四种身份在本地及远端批量构造、读取时只复制值，不重新装箱或创建附加对象。</summary>
    [TestCase("ns=65535;i=4294967295")]
    [TestCase("ns=65535;s=节点;😀")]
    [TestCase("ns=65535;g=00112233-4455-6677-8899-aabbccddeeff")]
    [TestCase("ns=65535;b=AQL/")]
    public void IdentityConstructionDoesNotAllocate(string identity)
    {
        var node = UaNodeId.Parse(identity);
        var values = new UaExpandedNodeId[1024];
        var nodes = new UaNodeId[values.Length];
        foreach (var uri in new string?[] { null, string.Empty, "urn:remote" })
            foreach (var server in new[] { 0u, uint.MaxValue })
            {
                StoreIdentities(node, uri, server, values, nodes);
                Assert.That(StoreIdentities(node, uri, server, values, nodes), Is.Zero);
            }
        Assert.That(nodes, Is.All.EqualTo(node));
        if (node.Kind == UaNodeId.OpaqueKind)
        {
            Assert.That(MemoryMarshal.TryGetArray(node.OpaqueIdentifier, out var original), Is.True);
            Assert.That(MemoryMarshal.TryGetArray(nodes[^1].OpaqueIdentifier, out var actual), Is.True);
            Assert.That(actual.Array, Is.SameAs(original.Array));
        }
    }

    /// <summary>将计量边界固定在独立调用内，避免外围案例数组和断言的分配移入批量构造窗口。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long StoreIdentities(UaNodeId node, string? uri, uint server, UaExpandedNodeId[] values, UaNodeId[] nodes)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var index = 0; index < values.Length; index++)
        {
            values[index] = new UaExpandedNodeId(node, uri, server);
            nodes[index] = values[index].NodeId;
        }
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    /// <summary>with 更新和对象初始化的每种次序都应保留其它字段，移除远端信息后可恢复本地身份。</summary>
    [TestCase("ns=65535;i=4294967295")]
    [TestCase("ns=65535;s=节点;😀")]
    [TestCase("ns=65535;g=00112233-4455-6677-8899-aabbccddeeff")]
    [TestCase("ns=65535;b=AQL/")]
    public void UpdatesPreserveIndependentFieldsAndValueEquality(string identity)
    {
        var node = UaNodeId.Parse(identity);
        var local = new UaExpandedNodeId(node);
        foreach (var uri in new[] { string.Empty, "urn:remote" })
            foreach (var server in new[] { 0u, uint.MaxValue })
            {
                var expected = new UaExpandedNodeId(node, uri, server);
                var changed = local with { ServerIndex = server, NamespaceUri = uri };
                var initialized = new UaExpandedNodeId { NamespaceUri = uri, ServerIndex = server, NodeId = node };
                var independent = new UaExpandedNodeId(UaNodeId.Parse(identity), uri, server);
                Assert.That(changed, Is.EqualTo(expected));
                Assert.That(initialized, Is.EqualTo(expected));
                Assert.That(independent, Is.EqualTo(expected));
                Assert.That(independent.GetHashCode(), Is.EqualTo(expected.GetHashCode()));
                Assert.That(changed == expected, Is.True);
                Assert.That(changed != local, Is.True);
                var (actualNode, actualUri, actualServer) = changed;
                Assert.That(actualNode, Is.EqualTo(node));
                Assert.That(actualUri, Is.EqualTo(uri));
                Assert.That(actualServer, Is.EqualTo(server));
                Assert.That(changed with { NamespaceUri = null, ServerIndex = 0 }, Is.EqualTo(local));
                Assert.That(changed with { NodeId = default }, Is.EqualTo(new UaExpandedNodeId(default, uri, server)));
                Assert.That(expected.ToString(), Is.EqualTo($"UaExpandedNodeId {{ NodeId = {node}, NamespaceUri = {uri}, ServerIndex = {server} }}"));
            }
        Assert.That(default(UaExpandedNodeId), Is.EqualTo(new UaExpandedNodeId(default)));
    }
}
