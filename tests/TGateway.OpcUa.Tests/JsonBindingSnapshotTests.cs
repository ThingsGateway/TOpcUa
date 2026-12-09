using System;
using System.Text.Json.Nodes;

using NUnit.Framework;

namespace TGateway.OpcUa.Tests;

/// <summary>验证JSON结构绑定共享目录时仍保留构造代次、全目录命名空间校验和旧布局拒绝语义。</summary>
public sealed class JsonBindingSnapshotTests
{
    /// <summary>新增无关类型不能使既有绑定失效，根和嵌套描述器继续来自同一代目录。</summary>
    [Test]
    public void ExistingBindingSurvivesUnrelatedTypeRegistration()
    {
        var child = Descriptor(7001, "Child", "Number", UaNodeIds.Int32);
        var root = Descriptor(7003, "Root", "Child", child.DataTypeId);
        var registry = new UaComplexTypeRegistry();
        registry.Register(new[] { root, child });
        var binding = UaJsonNodeValueBinding.Structure(registry, root.DataTypeId, Context());
        registry.Register(new[] { Descriptor(7005, "Other", "Text", UaNodeIds.String) });
        var encoded = (UaExtensionObject)binding.Encode(JsonNode.Parse("""{"Child":{"Number":7}}""")).Value!;
        var decoded = registry.Decode(encoded)!;
        Assert.That(((UaStructureValue)decoded[0]!)[0], Is.EqualTo(7));
    }

    /// <summary>根布局替换后旧绑定明确拒绝，新绑定按新布局工作，不混用两代字段。</summary>
    [Test]
    public void ReplacedRootRejectsOldBindingAndNewBindingUsesNewLayout()
    {
        var original = Descriptor(7101, "Root", "Number", UaNodeIds.Int32);
        var registry = new UaComplexTypeRegistry();
        registry.Register(new[] { original });
        var old = UaJsonNodeValueBinding.Structure(registry, original.DataTypeId, Context());
        registry.Clear();
        var replacement = Descriptor(7101, "Root", "Caption", UaNodeIds.String);
        registry.Register(new[] { replacement });
        Assert.That(Assert.Throws<UaException>(() => old.Encode(JsonNode.Parse("""{"Number":7}""")))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        var current = UaJsonNodeValueBinding.Structure(registry, replacement.DataTypeId, Context());
        var encoded = (UaExtensionObject)current.Encode(JsonNode.Parse("""{"Caption":"current"}""")).Value!;
        Assert.That(registry.Decode(encoded)![0], Is.EqualTo("current"));
    }

    /// <summary>新增目录含无法解析的命名空间时，新建绑定仍验证全部类型，既有绑定继续持有原目录。</summary>
    [Test]
    public void NewBindingStillValidatesUnrelatedNamespaces()
    {
        var root = Descriptor(7201, "Root", "Number", UaNodeIds.Int32);
        var registry = new UaComplexTypeRegistry();
        registry.Register(new[] { root });
        var context = Context();
        var old = UaJsonNodeValueBinding.Structure(registry, root.DataTypeId, context);
        var foreign = new UaTypeDescriptor(new UaNodeId(7203, 2), new UaNodeId(7204, 2), "Foreign", UaTypeKind.Structure);
        registry.Register(new[] { foreign });
        Assert.Throws<ArgumentException>(() => UaJsonNodeValueBinding.Structure(registry, root.DataTypeId, context));
        var encoded = (UaExtensionObject)old.Encode(JsonNode.Parse("""{"Number":9}""")).Value!;
        Assert.That(registry.Decode(encoded)![0], Is.EqualTo(9));
    }

    /// <summary>用固定模型命名空间构造真实描述器，保持线上身份与编码身份分离。</summary>
    private static UaTypeDescriptor Descriptor(uint id, string name, string field, UaNodeId type) =>
        new(new UaNodeId(id, 1), new UaNodeId(id + 1, 1), name, UaTypeKind.Structure, new[] { new UaFieldDescriptor(field, type) });

    /// <summary>绑定上下文仅包含标准和当前模型命名空间，便于检出被跳过的全目录校验。</summary>
    private static UaTextEncodingContext Context() => new(new[] { UaNamespaceMetadataManager.StandardNamespaceUri, "urn:binding:test" });
}
