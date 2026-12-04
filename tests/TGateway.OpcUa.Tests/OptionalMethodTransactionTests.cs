using System;
using System.Collections.Generic;
using System.Threading.Tasks;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>可选输入参数的地址空间事务校验，非法元数据不得发布半份方法或推进模型版本。</summary>
public sealed class OptionalMethodTransactionTests
{
    /// <summary>缺少、重复、错名称、错类型和错秩分别拒绝，原地址空间仍能安装并执行下一份合法合同。</summary>
    [TestCase("missing", TestName = "OptionalMethodTransaction_MissingDescription")]
    [TestCase("duplicate", TestName = "OptionalMethodTransaction_DuplicateDescription")]
    [TestCase("name", TestName = "OptionalMethodTransaction_WrongName")]
    [TestCase("type", TestName = "OptionalMethodTransaction_WrongType")]
    [TestCase("rank", TestName = "OptionalMethodTransaction_WrongRank")]
    public async Task MalformedOptionalDescriptionsAreRejectedWithoutPartialModelChanges(string fault)
    {
        var space = new UaAddressSpace("urn:test:optional-transaction");
        var owner = new UaNode(new("Owner", 1), NodeClass.Object, new(1, "Owner"), new("Owner"), typeDefinition: UaNodeIds.BaseObjectType);
        var methodId = new UaNodeId("Method", 1);
        var method = new UaMethod(new[] { new Argument { Name = "Mode", DataType = UaNodeIds.UInt32, ValueRank = UaValueRanks.Scalar } },
            null, static (_, _) => ValueTask.FromResult(new CallMethodResult()), optionalInputCount: 1);
        var methodNode = new UaNode(methodId, NodeClass.Method, new(1, "Method"), new("Method"), method: method);
        var input = method.CreateArgumentsNode(new("Inputs", 1), true);
        var nodes = new List<UaNode> { owner, methodNode, input };
        var references = new List<UaModelReference> { new(owner.NodeId, UaNodeIds.HasComponent, methodId), new(methodId, UaNodeIds.HasProperty, input.NodeId) };
        if (fault != "missing")
        {
            var description = fault is "name" or "type" or "rank"
                ? new UaNode(new("Optional", 1), NodeClass.Variable, new(0, fault == "name" ? "Wrong" : "Mode"), new("Mode"),
                    fault == "type" ? UaNodeIds.Boolean : UaNodeIds.UInt32,
                    valueRank: fault == "rank" ? UaValueRanks.OneDimension : UaValueRanks.Scalar, typeDefinition: UaNodeIds.BaseDataVariableType)
                : method.CreateOptionalInputNode(new("Optional", 1), 0);
            nodes.Add(description); references.Add(new(methodId, UaNodeIds.HasOptionalInputArgumentDescription, description.NodeId));
            if (fault == "duplicate")
            {
                var duplicate = method.CreateOptionalInputNode(new("Duplicate", 1), 0);
                nodes.Add(duplicate); references.Add(new(methodId, UaNodeIds.HasOptionalInputArgumentDescription, duplicate.NodeId));
            }
        }
        var version = space.ModelVersion;
        Assert.Throws<ArgumentException>(() => space.ApplyUpdate(new UaAddressSpaceUpdate(nodes, addedReferences: references)));
        Assert.That(space.ModelVersion, Is.EqualTo(version));
        Assert.That(space.TryGetNode(owner.NodeId, out _), Is.False);
        Assert.That(space.TryGetNode(methodId, out _), Is.False);
        var correct = method.CreateOptionalInputNode(new("CorrectOptional", 1), 0);
        space.ApplyUpdate(new UaAddressSpaceUpdate(new[] { owner, methodNode, input, correct }, addedReferences: new[] {
            new UaModelReference(owner.NodeId, UaNodeIds.HasComponent, methodId), new(methodId, UaNodeIds.HasProperty, input.NodeId),
            new(methodId, UaNodeIds.HasOptionalInputArgumentDescription, correct.NodeId) }));
        var result = await space.CallAsync(new CallMethodRequest { ObjectId = owner.NodeId, MethodId = methodId });
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.Good));
    }
}
