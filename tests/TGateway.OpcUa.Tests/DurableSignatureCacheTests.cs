using System;
using System.Threading.Tasks;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>通过真实模型写入验证签名复用的失效范围、限额和摘要所有权。</summary>
public sealed class DurableSignatureCacheTests
{
    /// <summary>各类声明用独立节点，避免不相关约束遮蔽目标字段的签名变化。</summary>
    private static readonly UaNodeId Scalar = new("signature-scalar", 1), Vector = new("signature-vector", 1),
        Object = new("signature-object", 1), Type = new("signature-object-type", 1), Enumeration = new("signature-enum", 1);

    /// <summary>夹具只开放本组需要变更的标准声明属性。</summary>
    private const AttributeWriteMask Writable = AttributeWriteMask.BrowseName | AttributeWriteMask.IsAbstract
        | AttributeWriteMask.EventNotifier | AttributeWriteMask.DataType | AttributeWriteMask.ValueRank
        | AttributeWriteMask.ArrayDimensions | AttributeWriteMask.DataTypeDefinition;

    /// <summary>等值配额对象及并发读取均应得到内容相同、互不覆盖的摘要。</summary>
    [Test]
    public void RepeatedAndConcurrentSignaturesKeepIndependentResults()
    {
        var space = CreateSpace();
        var expected = space.DurableModelSignature(UaEncodingLimits.Default);
        var first = space.DurableModelSignature(new UaEncodingLimits());
        Assert.That(first, Is.EqualTo(expected));
        Assert.That(first, Is.Not.SameAs(expected));
        first.AsSpan().Fill(0);
        Parallel.For(0, 128, _ =>
        {
            var next = space.DurableModelSignature(UaEncodingLimits.Default);
            Assert.That(next, Is.EqualTo(expected));
            next.AsSpan().Fill(0xff);
        });
        Assert.That(space.DurableModelSignature(new UaEncodingLimits()), Is.EqualTo(expected));
    }

    /// <summary>已缓存的宽限额结果不能掩盖后续严格字节或数组限额的失败，失败后原限额仍可用。</summary>
    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    public void StricterEncodingLimitsAreStillEnforced(int kind)
    {
        var space = CreateSpace();
        var expected = space.DurableModelSignature(UaEncodingLimits.Default);
        var limits = kind switch
        {
            0 => new UaEncodingLimits(maxMessageLength: 8, maxByteStringLength: 8),
            1 => new UaEncodingLimits(maxByteStringLength: 1),
            _ => new UaEncodingLimits(maxArrayLength: 0)
        };
        Assert.That(Assert.Throws<UaException>(() => space.DurableModelSignature(limits))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(space.DurableModelSignature(UaEncodingLimits.Default), Is.EqualTo(expected));
    }

    /// <summary>当前签名只含一层Variant，最小合法深度仍应成功，不人为收紧已有编码合同。</summary>
    [Test]
    public void MinimumDepthKeepsTheSameSignature()
    {
        var space = CreateSpace();
        var expected = space.DurableModelSignature(UaEncodingLimits.Default);
        Assert.That(space.DurableModelSignature(new UaEncodingLimits(maxDepth: 1)), Is.EqualTo(expected));
    }

    /// <summary>签名中的每种可写声明字段变化均需作废旧结果，在线写入仍由原校验入口处理。</summary>
    [TestCase(UaAttributeIds.BrowseName)]
    [TestCase(UaAttributeIds.IsAbstract)]
    [TestCase(UaAttributeIds.EventNotifier)]
    [TestCase(UaAttributeIds.DataType)]
    [TestCase(UaAttributeIds.ValueRank)]
    [TestCase(UaAttributeIds.ArrayDimensions)]
    [TestCase(UaAttributeIds.DataTypeDefinition)]
    public void DeclarationChangesInvalidateTheSignature(uint attribute)
    {
        var space = CreateSpace();
        var before = space.DurableModelSignature(UaEncodingLimits.Default);
        var target = attribute switch
        {
            UaAttributeIds.IsAbstract => Type,
            UaAttributeIds.EventNotifier or UaAttributeIds.BrowseName => Object,
            UaAttributeIds.ArrayDimensions => Vector,
            UaAttributeIds.DataTypeDefinition => Enumeration,
            _ => Scalar
        };
        var value = attribute switch
        {
            UaAttributeIds.BrowseName => new UaVariant(UaBuiltInType.QualifiedName, new UaQualifiedName(1, "Renamed")),
            UaAttributeIds.IsAbstract => UaVariant.FromBoolean(true),
            UaAttributeIds.EventNotifier => UaVariant.FromByte((byte)EventNotifierType.SubscribeToEvents),
            UaAttributeIds.DataType => new UaVariant(UaBuiltInType.NodeId, UaNodeIds.Number),
            UaAttributeIds.ValueRank => UaVariant.FromInt32(UaValueRanks.Scalar),
            UaAttributeIds.ArrayDimensions => new UaVariant(UaBuiltInType.UInt32, new uint[] { 2 }, true),
            _ => new UaVariant(UaBuiltInType.ExtensionObject, UaMessageEncoding.EncodeExtension(Definition(1)))
        };
        Assert.That(space.WriteAttribute(new WriteValue { NodeId = target, AttributeId = attribute, Value = new UaDataValue(value) }, DateTime.UtcNow, null),
            Is.EqualTo(UaStatusCodes.Good));
        Assert.That(space.DurableModelSignature(UaEncodingLimits.Default), Is.Not.EqualTo(before));
    }

    /// <summary>底层增节点和引用不推进公开批次版本，结构写入戳仍须使节点、引用及类型定义进入新摘要。</summary>
    [Test]
    public void LowLevelMutationsInvalidateWithoutAPublishedVersionChange()
    {
        var space = CreateSpace();
        var version = space.ModelVersion;
        var before = space.DurableModelSignature(UaEncodingLimits.Default);
        var extra = new UaNodeId("signature-added", 1);
        space.AddNode(new UaNode(extra, NodeClass.Object, new(1, "Added"), default));
        var added = space.DurableModelSignature(UaEncodingLimits.Default);
        Assert.That(added, Is.Not.EqualTo(before));
        Assert.That(space.ModelVersion, Is.EqualTo(version));
        space.AddReference(Object, UaNodeIds.HasComponent, extra);
        var linked = space.DurableModelSignature(UaEncodingLimits.Default);
        Assert.That(linked, Is.Not.EqualTo(added));
        Assert.That(space.ModelVersion, Is.EqualTo(version));
        space.AddReference(extra, UaNodeIds.HasTypeDefinition, UaNodeIds.FolderType);
        Assert.That(space.DurableModelSignature(UaEncodingLimits.Default), Is.Not.EqualTo(linked));
        Assert.That(space.ModelVersion, Is.EqualTo(version));
    }

    /// <summary>批次替换可变更节点类别，撤销该批变更后摘要恢复；失败事务不能污染已发布模型。</summary>
    [Test]
    public void TransactionsReplaceNodeKindsAndRestoreTheOriginalGraph()
    {
        var space = CreateSpace();
        var before = space.DurableModelSignature(UaEncodingLimits.Default);
        var id = new UaNodeId("signature-transaction", 1);
        space.ApplyUpdate(new UaAddressSpaceUpdate(addedNodes: new[] { new UaNode(id, NodeClass.Object, new(1, "Changed"), default) }));
        var objectSignature = space.DurableModelSignature(UaEncodingLimits.Default);
        Assert.That(objectSignature, Is.Not.EqualTo(before));
        space.ApplyUpdate(new UaAddressSpaceUpdate(addedNodes: new[] { new UaNode(id, NodeClass.View, new(1, "Changed"), default) }, removedNodes: new[] { id }));
        Assert.That(space.DurableModelSignature(UaEncodingLimits.Default), Is.Not.EqualTo(objectSignature));
        space.ApplyUpdate(new UaAddressSpaceUpdate(removedNodes: new[] { id }));
        Assert.That(space.DurableModelSignature(UaEncodingLimits.Default), Is.EqualTo(before));
        Assert.That(Assert.Throws<UaException>(() => space.ApplyUpdate(new UaAddressSpaceUpdate(addedNodes: new[] { new UaNode(Scalar, NodeClass.Object, new(1, "Duplicate"), default) })))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadNodeIdExists));
        Assert.That(space.DurableModelSignature(UaEncodingLimits.Default), Is.EqualTo(before));
    }

    /// <summary>实时Value和展示文案不参与持久模型身份，更新后摘要内容保持原合同。</summary>
    [Test]
    public void RuntimeValuesDoNotChangeModelIdentity()
    {
        var space = CreateSpace();
        var before = space.DurableModelSignature(UaEncodingLimits.Default);
        Assert.That(space.TryGetNode(Scalar, out var node), Is.True);
        node!.UpdateValue(new UaDataValue(UaVariant.FromInt32(99)));
        Assert.That(space.DurableModelSignature(UaEncodingLimits.Default), Is.EqualTo(before));
    }

    /// <summary>创建真实地址空间和可写声明，不通过反射或测试专用入口改变内部状态。</summary>
    private static UaAddressSpace CreateSpace()
    {
        var space = new UaAddressSpace("urn:signature:tests");
        var options = new UaNodeOptions { WriteMask = (uint)Writable, UserWriteMask = (uint)Writable };
        space.AddNode(new UaNode(Scalar, NodeClass.Variable, new(1, "Scalar"), default, UaNodeIds.Int32,
            new UaDataValue(UaVariant.FromInt32(42)), valueRank: UaValueRanks.Any, options: options));
        space.AddNode(new UaNode(Vector, NodeClass.Variable, new(1, "Vector"), default, UaNodeIds.Int32,
            new UaDataValue(new UaVariant(UaBuiltInType.Int32, new[] { 1, 2 }, true)), valueRank: UaValueRanks.OneDimension,
            options: options with { ArrayDimensions = new uint[] { 0 } }));
        space.AddNode(new UaNode(Object, NodeClass.Object, new(1, "Object"), default, options: options));
        space.AddNode(new UaNode(Type, NodeClass.ObjectType, new(1, "Type"), default, options: options));
        space.AddNode(new UaNode(Enumeration, NodeClass.DataType, new(1, "Enum"), default, dataTypeDefinition: Definition(0), options: options));
        space.AddReference(UaNodeIds.Enumeration, UaNodeIds.HasSubtype, Enumeration);
        return space;
    }

    /// <summary>合法枚举定义只改变数值，确保摘要能感知类型定义正文。</summary>
    private static EnumDefinition Definition(long value) => new() { Fields = new[] { new EnumField { Name = "State", Value = value } } };
}
