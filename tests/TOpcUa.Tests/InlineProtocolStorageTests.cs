using System;
using System.Buffers;
using System.Runtime.InteropServices;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>生成模型内部展开值字段后，四种身份、存在状态和独占结果仍遵循公开协议合同。</summary>
public sealed class InlineProtocolStorageTests
{
    /// <summary>真实生成模型的批量分配须保持内联存储预算，防止模板改动恢复复合字段的逐对象填充。</summary>
    [Test]
    public void GeneratedBrowseModelsStayWithinObjectBudget()
    {
        if (IntPtr.Size != sizeof(long)) return;
        const int count = 1024, maximumObjectBytes = 120;
        var values = new ReferenceDescription[count];
        for (var pass = 0; pass < 2; pass++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var index = 0; index < values.Length; index++) values[index] = new ReferenceDescription();
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            if (pass != 0) Assert.That(allocated, Is.LessThanOrEqualTo(count * maximumObjectBytes));
        }
        GC.KeepAlive(values);
    }

    /// <summary>重复填充和重置模型不得遗留前一个扩展身份的 URI、服务器或名称。</summary>
    [TestCase("ns=65535;i=4294967295")]
    [TestCase("ns=65535;s=节点;😀")]
    [TestCase("ns=65535;g=00112233-4455-6677-8899-aabbccddeeff")]
    [TestCase("ns=65535;b=AQL/")]
    public void ExpandedAndQualifiedFieldsPreserveCompleteValues(string identity)
    {
        var node = UaNodeId.Parse(identity);
        var value = new ReferenceDescription
        {
            ReferenceTypeId = UaNodeIds.HasComponent,
            IsForward = true,
            NodeClass = NodeClass.Variable,
            DisplayName = new UaLocalizedText("显示", "zh-CN")
        };
        foreach (var uri in new string?[] { null, string.Empty, "urn:remote" })
            foreach (var server in new[] { 0u, uint.MaxValue })
                foreach (var name in new string?[] { null, string.Empty, "名称😀" })
                {
                    value.NodeId = new UaExpandedNodeId(node, uri, server);
                    value.TypeDefinition = new UaExpandedNodeId(UaNodeIds.BaseDataVariableType, "urn:types", uint.MaxValue);
                    value.BrowseName = new UaQualifiedName(ushort.MaxValue, name);
                    var expected = EncodeFields(value);
                    var writerOutput = new ArrayBufferWriter<byte>();
                    var writer = new UaBinaryWriter(writerOutput);
                    UaProtocolCodec.WriteReferenceDescription(ref writer, value);
                    Assert.That(writerOutput.WrittenSpan.ToArray(), Is.EqualTo(expected));
                    var reader = new UaBinaryReader(expected);
                    var decoded = UaProtocolCodec.ReadReferenceDescription(ref reader);
                    reader.EnsureEnd();
                    Assert.That(decoded.NodeId, Is.EqualTo(new UaExpandedNodeId(uri == null ? node : LocalIdentifier(node), uri, server)));
                    Assert.That(decoded.TypeDefinition, Is.EqualTo(value.TypeDefinition));
                    Assert.That(decoded.BrowseName, Is.EqualTo(value.BrowseName));
                    Assert.That(decoded.DisplayName, Is.EqualTo(value.DisplayName));
                    Array.Clear(expected);
                    Assert.That(decoded.NodeId.NodeId.Kind, Is.EqualTo(node.Kind));
                    Assert.That(decoded.BrowseName.Name, Is.EqualTo(name));
                    value.NodeId = default;
                    value.TypeDefinition = default;
                    value.BrowseName = default;
                    Assert.That(value.NodeId, Is.EqualTo(default(UaExpandedNodeId)));
                    Assert.That(value.TypeDefinition, Is.EqualTo(default(UaExpandedNodeId)));
                    Assert.That(value.BrowseName, Is.EqualTo(default(UaQualifiedName)));
                }
    }

    /// <summary>直接复制节点值存储应保留其已有不透明数组，不因属性读取重新复制或装箱身份。</summary>
    [Test]
    public void ModelPropertiesRetainOpaqueIdentityOwnership()
    {
        var source = new byte[] { 1, 2, 255 };
        var node = new UaNodeId(source, ushort.MaxValue);
        var value = new ReferenceDescription { NodeId = new UaExpandedNodeId(node, string.Empty, uint.MaxValue) };
        source.AsSpan().Clear();
        Assert.That(value.NodeId.NodeId.OpaqueIdentifier.ToArray(), Is.EqualTo(new byte[] { 1, 2, 255 }));
        Assert.That(MemoryMarshal.TryGetArray(node.OpaqueIdentifier, out var original), Is.True);
        Assert.That(MemoryMarshal.TryGetArray(value.NodeId.NodeId.OpaqueIdentifier, out var stored), Is.True);
        Assert.That(stored.Array, Is.SameAs(original.Array));
        Assert.That(value.NodeId.NamespaceUri, Is.EqualTo(string.Empty));
        Assert.That(value.NodeId.ServerIndex, Is.EqualTo(uint.MaxValue));
    }

    /// <summary>Binary、JSON 和 XML 使用相同公开属性，内部存储不能使任一 codec 丢失远端身份或空名称。</summary>
    [TestCase("Binary")]
    [TestCase("Json")]
    [TestCase("Xml")]
    public void AllCodecsPreserveRemoteReferenceFields(string encoding)
    {
        var source = new ReferenceDescription
        {
            ReferenceTypeId = UaNodeIds.HasComponent,
            IsForward = true,
            NodeId = new UaExpandedNodeId(new UaNodeId("远端😀"), "urn:remote", uint.MaxValue),
            TypeDefinition = new UaExpandedNodeId(UaNodeIds.BaseDataVariableType),
            BrowseName = new UaQualifiedName(1, string.Empty),
            NodeClass = NodeClass.Variable,
            DisplayName = new UaLocalizedText("节点", "zh-CN")
        };
        var context = new UaTextEncodingContext(new[] { UaBinarySchema.UaNamespaceUri, "urn:local" });
        var decoded = encoding switch
        {
            "Json" => UaJsonEncoding.DecodeMessage(UaJsonEncoding.EncodeMessage(source, context), context),
            "Xml" => UaXmlEncoding.DecodeMessage(UaXmlEncoding.EncodeMessage(source, context), context),
            _ => UaMessageEncoding.DecodeExtension(UaMessageEncoding.EncodeExtension(source))!
        };
        Assert.That(decoded, Is.TypeOf<ReferenceDescription>());
        var reference = (ReferenceDescription)decoded;
        Assert.That(reference.NodeId, Is.EqualTo(source.NodeId));
        Assert.That(reference.TypeDefinition, Is.EqualTo(source.TypeDefinition));
        Assert.That(reference.BrowseName, Is.EqualTo(source.BrowseName));
        Assert.That(reference.DisplayName, Is.EqualTo(source.DisplayName));
        Assert.That(reference.ReferenceTypeId, Is.EqualTo(source.ReferenceTypeId));
        Assert.That(reference.IsForward, Is.EqualTo(source.IsForward));
        Assert.That(reference.NodeClass, Is.EqualTo(source.NodeClass));
    }

    /// <summary>手工按标准顺序写出字段，用独立边界验证生成模型的完整线正文。</summary>
    private static byte[] EncodeFields(ReferenceDescription value)
    {
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        writer.WriteNodeId(value.ReferenceTypeId);
        writer.WriteBoolean(value.IsForward);
        writer.WriteExpandedNodeId(value.NodeId);
        writer.WriteQualifiedName(value.BrowseName);
        writer.WriteLocalizedText(value.DisplayName);
        writer.WriteUInt32((uint)value.NodeClass);
        writer.WriteExpandedNodeId(value.TypeDefinition);
        return output.WrittenSpan.ToArray();
    }

    /// <summary>协议 URI 会覆盖线上命名空间索引，标识内容保持原样。</summary>
    private static UaNodeId LocalIdentifier(UaNodeId value) => value.Kind switch
    {
        0 => new UaNodeId(value.NumericIdentifier),
        1 => new UaNodeId(value.StringIdentifier!),
        UaNodeId.GuidKind => new UaNodeId(value.GuidIdentifier),
        _ => new UaNodeId(value.OpaqueIdentifier.Span)
    };
}
