using System;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>模型保留编号归属时，已退役节点和正文仍应随最后一个实际消费者释放。</summary>
[NonParallelizable]
public sealed class NodeSetOwnershipLifetimeTests
{
    /// <summary>模型编号在宿主命名空间之后分配，测试通过同一 URI 重建替换文档。</summary>
    private const string ModelUri = "urn:test:nodeset:ownership-lifetime";

    /// <summary>较大的变量正文用于区分节点所有权目录与活跃地址空间的实际持有。</summary>
    private const int PayloadLength = 128 * 1024;

    /// <summary>直接删除和批量删除均释放原实例，模型清单中的编号仍保留到显式卸载。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void DeletedModelNodesDoNotRemainAliveThroughTheCatalog(bool batch)
    {
        var space = CreateSpace();
        var observed = StorePayload(space);
        Remove(space, batch);
        Collect();
        Assert.That(observed.Node.IsAlive, Is.False);
        Assert.That(observed.Payload.IsAlive, Is.False);
        Assert.That(space.TryGetNode(PayloadId, out _), Is.False);
        Assert.That(space.GetNodeSetModels().Single().Nodes, Does.Contain(PayloadId));
        GC.KeepAlive(space);
    }

    /// <summary>删除后的编号仍属于原模型，另一个模型不能趁节点缺席接管该编号。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void DeletedIdentifiersStayReservedUntilModelRemoval(bool batch)
    {
        var space = CreateSpace();
        Remove(space, batch);
        var conflicting = UaNodeSet.Parse(Encoding.UTF8.GetBytes($$"""
            <UANodeSet xmlns="http://opcfoundation.org/UA/2011/03/UANodeSet.xsd">
              <NamespaceUris><Uri>{{ModelUri}}</Uri><Uri>urn:test:nodeset:other-owner</Uri></NamespaceUris>
              <Models><Model ModelUri="urn:test:nodeset:other-owner" Version="1.0" /></Models>
              <UAVariable NodeId="ns=1;s=Payload" BrowseName="1:Payload" DataType="ByteString" />
            </UANodeSet>
            """));
        var version = space.ModelVersion;
        var failure = Assert.Throws<UaException>(() => space.InstallNodeSets(new[] { conflicting }));
        Assert.That(failure!.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdExists));
        Assert.That(space.ModelVersion, Is.EqualTo(version));
        Assert.That(space.GetNodeSetModels().Single().ModelUri, Is.EqualTo(ModelUri));
        space.InstallNodeSets(new[] { Model() });
        Assert.That(space.TryGetNode(PayloadId, out var replacement), Is.True);
        Assert.That(replacement!.Read(UaAttributeIds.Value).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        space.RemoveNodeSets(new[] { ModelUri });
        Assert.That(space.TryGetNode(PayloadId, out _), Is.False);
        Assert.That(space.GetNodeSetModels(), Is.Empty);
    }

    /// <summary>失败事务中的删除不能改变原目录；后续卸载仍能发现并退役原节点。</summary>
    [Test]
    public void FailedUpdatePreservesOwnershipAndRetirement()
    {
        var space = CreateSpace();
        var original = FindPayload(space);
        var version = space.ModelVersion;
        var failure = Assert.Throws<UaException>(() => space.ApplyUpdate(new(
            removedNodes: new[] { PayloadId },
            addedReferences: new[] { new UaModelReference(PayloadId, UaNodeIds.Organizes, UaNodeIds.ObjectsFolder) })));
        Assert.That(failure!.StatusCode, Is.EqualTo(UaStatusCodes.BadSourceNodeIdInvalid));
        Assert.That(space.ModelVersion, Is.EqualTo(version));
        Assert.That(FindPayload(space), Is.SameAs(original));
        Assert.That(original.Read(UaAttributeIds.Value).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        space.RemoveNodeSets(new[] { ModelUri });
        Assert.That(space.TryGetNode(PayloadId, out _), Is.False);
        Assert.That(original.Read(UaAttributeIds.Value).StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
    }

    /// <summary>替换准备提前登记新实例，退役旧实例时不能同时抹掉新实例的所有权。</summary>
    [Test]
    public void ReplacingModelKeepsNewNodesOwnedUntilRemoval()
    {
        var space = CreateSpace();
        var original = FindPayload(space);
        space.InstallNodeSets(new[] { Model() });
        var replacement = FindPayload(space);
        Assert.That(replacement, Is.Not.SameAs(original));
        Assert.That(original.Read(UaAttributeIds.Value).StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        space.RemoveNodeSets(new[] { ModelUri });
        Assert.That(space.TryGetNode(PayloadId, out _), Is.False);
        Assert.That(replacement.Read(UaAttributeIds.Value).StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
    }

    /// <summary>宿主仍保留节点时可观察退役状态；释放宿主引用后不应再由目录延长其寿命。</summary>
    [Test]
    public void ManualReplacementSurvivesModelRemoval()
    {
        var space = CreateSpace();
        var original = FindPayload(space);
        Remove(space, false);
        Assert.That(original.Read(UaAttributeIds.Value).StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        var manual = new UaNode(PayloadId, NodeClass.Variable, new(2, "Manual"), default,
            UaNodeIds.Int32, new(UaVariant.FromInt32(123)));
        space.AddNode(manual);
        space.RemoveNodeSets(new[] { ModelUri });
        Assert.That(FindPayload(space), Is.SameAs(manual));
        Assert.That(manual.Read(UaAttributeIds.Value).Value!.Value.GetInt32(), Is.EqualTo(123));
    }

    /// <summary>模型中的正文节点使用稳定字符串编号。</summary>
    private static UaNodeId PayloadId => new("Payload", 2);

    /// <summary>每个用例使用独立地址空间，避免静态宿主成为被观察节点的额外根。</summary>
    private static UaAddressSpace CreateSpace()
    {
        var space = new UaAddressSpace("urn:test:host");
        space.InstallNodeSets(new[] { Model() });
        return space;
    }

    /// <summary>两节点文档同时覆盖单点删除及多节点事务删除。</summary>
    private static UaNodeSet Model() => UaNodeSet.Parse(Encoding.UTF8.GetBytes($$"""
        <UANodeSet xmlns="http://opcfoundation.org/UA/2011/03/UANodeSet.xsd" xmlns:uax="http://opcfoundation.org/UA/2008/02/Types.xsd">
          <NamespaceUris><Uri>{{ModelUri}}</Uri></NamespaceUris>
          <Models><Model ModelUri="{{ModelUri}}" Version="1.0" /></Models>
          <UAVariable NodeId="ns=1;s=Payload" BrowseName="1:Payload" DataType="ByteString" AccessLevel="3">
            <Value><uax:ByteString>AA==</uax:ByteString></Value>
          </UAVariable>
          <UAVariable NodeId="ns=1;s=Companion" BrowseName="1:Companion" DataType="ByteString" />
        </UANodeSet>
        """));

    /// <summary>读取现有节点通过公开查询，不绕过目录或读取内部字段。</summary>
    private static UaNode FindPayload(UaAddressSpace space)
    {
        Assert.That(space.TryGetNode(PayloadId, out var node), Is.True);
        return node!;
    }

    /// <summary>独立栈帧只返回弱引用，GC 验证不被测试局部变量延长生命周期。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference Node, WeakReference Payload) StorePayload(UaAddressSpace space)
    {
        var node = FindPayload(space);
        var payload = new byte[PayloadLength];
        payload[0] = 1;
        Assert.That(node.Write(new(new(UaBuiltInType.ByteString, payload)), DateTime.UtcNow), Is.EqualTo(UaStatusCodes.Good));
        return (new(node), new(payload));
    }

    /// <summary>批量分支同时删除两个节点，确保命中批量节点索引更新路径。</summary>
    private static void Remove(UaAddressSpace space, bool batch)
    {
        if (batch)
            space.ApplyUpdate(new(removedNodes: new[] { PayloadId, new UaNodeId("Companion", 2) }));
        else
            Assert.That(space.DeleteNode(new() { NodeId = PayloadId, DeleteTargetReferences = true }), Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>仅验证完整 GC 后的引用存活，不将强制收集当作自然 GC 或分配性能指标。</summary>
    private static void Collect()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }
}
