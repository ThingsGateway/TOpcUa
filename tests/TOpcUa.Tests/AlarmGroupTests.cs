using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>告警组的公开宿主API与真实标准引用保持一致，覆盖动态成员、类型合同及删除重建所有权。</summary>
public sealed class AlarmGroupTests
{
    /// <summary>宿主增删和标准模型事务共用成员目录，旧返回数组不能修改缓存，GetGroupMemberships读取实际逆向引用。</summary>
    [Test]
    public async Task DynamicMembershipsFollowBothTypedAndStandardReferenceUpdates()
    {
        await using var server = new UaServer();
        var alarm = server.Conditions.Create(new UaConditionOptions { NodeId = new("member", 1), Name = "member" });
        var group = server.Conditions.CreateGroup(new UaAlarmGroupOptions { NodeId = new("group", 1), Name = "group" });
        Assert.That(group.GetMemberIds(), Is.Empty);
        Assert.That(group.AddMember(alarm), Is.True);
        Assert.That(group.AddMember(alarm.NodeId), Is.False);
        Assert.That(group.GetMemberIds(), Is.EqualTo(new[] { alarm.NodeId }));
        var copy = group.GetMemberIds();
        copy[0] = UaNodeIds.Server;
        Assert.That(group.GetMemberIds(), Is.EqualTo(new[] { alarm.NodeId }));
        Assert.That(alarm.GetGroupMemberships(), Is.EqualTo(new[] { group.NodeId }));
        Assert.That(group.RemoveMember(alarm.NodeId), Is.True);
        Assert.That(group.RemoveMember(alarm.NodeId), Is.False);
        Assert.That(alarm.GetGroupMemberships(), Is.Empty);
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(addedReferences: new[] { new UaModelReference(group.NodeId, UaNodeIds.AlarmGroupMember, alarm.NodeId) }));
        Assert.That(group.GetMemberIds(), Is.EqualTo(new[] { alarm.NodeId }));
        var called = await server.AddressSpace.CallAsync(new CallMethodRequest { ObjectId = alarm.NodeId, MethodId = UaNodeIds.AlarmConditionTypeGetGroupMemberships });
        Assert.That(called.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That((UaNodeId[])called.OutputArguments!.Single().Value!, Is.EqualTo(new[] { group.NodeId }));
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(removedReferences: new[] { new UaModelReference(group.NodeId, UaNodeIds.AlarmGroupMember, alarm.NodeId) }));
        Assert.That(group.GetMemberIds(), Is.Empty);
        Assert.That(alarm.GetGroupMemberships(), Is.Empty);
    }

    /// <summary>直接引用增删也使成员缓存失效，低层构建入口不发布批次版本时仍读取当前模型。</summary>
    [Test]
    public async Task DirectReferenceChangesInvalidateMemberSnapshots()
    {
        await using var server = new UaServer();
        var alarm = server.Conditions.Create(new UaConditionOptions { NodeId = new("direct-member", 1), Name = "member" });
        var group = server.Conditions.CreateGroup(new UaAlarmGroupOptions { NodeId = new("direct-group", 1), Name = "group" });
        Assert.That(group.GetMemberIds(), Is.Empty);
        server.AddressSpace.AddReference(group.NodeId, UaNodeIds.AlarmGroupMember, alarm.NodeId);
        Assert.That(group.GetMemberIds(), Is.EqualTo(new[] { alarm.NodeId }));
        Assert.That(server.AddressSpace.DeleteReference(new()
        {
            SourceNodeId = group.NodeId,
            ReferenceTypeId = UaNodeIds.AlarmGroupMember,
            IsForward = true,
            TargetNodeId = new(alarm.NodeId),
            DeleteBidirectional = true
        }), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(group.GetMemberIds(), Is.Empty);
        Assert.That(group.AddMember(alarm), Is.True);
        Assert.That(group.GetMemberIds(), Is.EqualTo(new[] { alarm.NodeId }));
    }

    /// <summary>普通组只组织告警，抑制组使用专用派生引用允许布尔标量；错误节点不留下成员关系。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task MemberTypesAndReferenceSubtypesMatchTheActualGroupContract(bool suppression)
    {
        await using var server = new UaServer();
        var group = server.Conditions.CreateGroup(new UaAlarmGroupOptions
        {
            NodeId = new("typed-group", 1),
            Name = "typed-group",
            TypeDefinition = suppression ? UaNodeIds.AlarmSuppressionGroupType : UaNodeIds.AlarmGroupType
        });
        var boolean = new UaNode(new UaNodeId("maintenance", 1), NodeClass.Variable, new UaQualifiedName(1, "maintenance"),
            new UaLocalizedText("maintenance"), UaNodeIds.Boolean, new UaDataValue(UaVariant.FromBoolean(true)), typeDefinition: UaNodeIds.BaseDataVariableType);
        var text = new UaNode(new UaNodeId("wrong-input", 1), NodeClass.Variable, new UaQualifiedName(1, "wrong-input"),
            new UaLocalizedText("wrong-input"), UaNodeIds.String, typeDefinition: UaNodeIds.BaseDataVariableType);
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(new[] { boolean, text }));
        if (suppression) Assert.That(group.AddMember(boolean.NodeId), Is.True);
        else Assert.That(Assert.Throws<UaException>(() => group.AddMember(boolean.NodeId))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeDefinitionInvalid));
        Assert.That(Assert.Throws<UaException>(() => group.AddMember(text.NodeId))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeDefinitionInvalid));
        Assert.That(Assert.Throws<UaException>(() => group.AddMember(UaNodeIds.Server))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeDefinitionInvalid));
        var alarm = server.Conditions.Create(new UaConditionOptions { NodeId = new("typed-member", 1), Name = "typed-member" });
        Assert.That(group.AddMember(alarm), Is.True);
        var references = server.AddressSpace.Browse(new BrowseDescription
        {
            NodeId = group.NodeId,
            BrowseDirection = BrowseDirection.Forward,
            ReferenceTypeId = UaNodeIds.AlarmGroupMember,
            IncludeSubtypes = true,
            ResultMask = UaBrowseResultMasks.All
        });
        Assert.That(references, Has.Length.EqualTo(suppression ? 2 : 1));
        Assert.That(references.All(value => value.ReferenceTypeId == (suppression ? UaNodeIds.AlarmSuppressionGroupMember : UaNodeIds.AlarmGroupMember)), Is.True);
        group.Remove();
        Assert.That(alarm.Current.Enabled, Is.True);
        Assert.That(alarm.GetGroupMemberships(), Is.Empty);
    }

    /// <summary>删除重建和跨服务器的同NodeId均不转移旧包装器所有权，替代组及告警仍可正常使用。</summary>
    [Test]
    public async Task RemovedOrForeignInstancesCannotMutateAReplacementGroup()
    {
        await using var server = new UaServer();
        await using var foreign = new UaServer();
        var options = new UaAlarmGroupOptions { NodeId = new("owned-group", 1), Name = "owned-group" };
        var group = server.Conditions.CreateGroup(options);
        var alarmOptions = new UaConditionOptions { NodeId = new("owned-member", 1), Name = "owned-member" };
        var alarm = server.Conditions.Create(alarmOptions);
        var other = foreign.Conditions.Create(alarmOptions);
        Assert.That(Assert.Throws<UaException>(() => group.AddMember(other))!.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        Assert.That(group.GetMemberIds(), Is.Empty);
        Assert.That(group.AddMember(alarm), Is.True);
        Assert.That(server.Conditions.Remove(alarm.NodeId), Is.True);
        var replacementAlarm = server.Conditions.Create(alarmOptions);
        Assert.That(group.GetMemberIds(), Is.Empty);
        Assert.That(Assert.Throws<UaException>(() => group.AddMember(alarm))!.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        group.Remove();
        var replacement = server.Conditions.CreateGroup(options);
        Assert.That(Assert.Throws<UaException>(() => group.AddMember(replacementAlarm))!.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        Assert.That(replacement.GetMemberIds(), Is.Empty);
        Assert.That(replacement.AddMember(replacementAlarm), Is.True);
        Assert.That(replacementAlarm.GetGroupMemberships(), Is.EqualTo(new[] { replacement.NodeId }));
    }

    /// <summary>源生成客户端经真实TCP看见动态成员，抑制组的子引用不会漏出标准GetGroupMemberships结果。</summary>
    [Test]
    public async Task GeneratedClientReadsDynamicMembershipsOverTcp()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var server = new UaServer();
        var alarm = server.Conditions.Create(new UaConditionOptions { NodeId = new("tcp-group-member", 1), Name = "tcp-group-member" });
        var group = server.Conditions.CreateGroup(new UaAlarmGroupOptions { NodeId = new("tcp-group", 1), Name = "tcp-group", TypeDefinition = UaNodeIds.AlarmSuppressionGroupType });
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var methods = new UaConditionClient(client);
        Assert.That((await methods.GetGroupMembershipsAsync(alarm.NodeId, timeout.Token)).ToArray(), Is.Empty);
        group.AddMember(alarm);
        Assert.That((await methods.GetGroupMembershipsAsync(alarm.NodeId, timeout.Token)).ToArray(), Is.EqualTo(new[] { group.NodeId }));
        group.RemoveMember(alarm.NodeId);
        Assert.That((await methods.GetGroupMembershipsAsync(alarm.NodeId, timeout.Token)).ToArray(), Is.Empty);
    }

    /// <summary>通过一次真实模型事务装入精确容量，超额类型化添加失败后原成员仍完整，移除后可继续写入。</summary>
    [Test]
    public async Task MemberCapacityRejectsTheNextReferenceWithoutLosingTheExistingDirectory()
    {
        await using var server = new UaServer();
        var group = server.Conditions.CreateGroup(new UaAlarmGroupOptions { NodeId = new("full-group", 1), Name = "full-group", TypeDefinition = UaNodeIds.AlarmSuppressionGroupType });
        var nodes = Enumerable.Range(0, UaAlarmGroup.MaximumMembers + 1).Select(index => new UaNode(new UaNodeId("capacity-input-" + index, 1), NodeClass.Variable,
            new UaQualifiedName(1, "input-" + index), new UaLocalizedText("input"), UaNodeIds.Boolean, typeDefinition: UaNodeIds.BaseDataVariableType)).ToArray();
        var references = nodes.Take(UaAlarmGroup.MaximumMembers).Select(node => new UaModelReference(group.NodeId, UaNodeIds.AlarmSuppressionGroupMember, node.NodeId)).ToArray();
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(nodes, addedReferences: references));
        Assert.That(group.GetMemberIds(), Has.Length.EqualTo(UaAlarmGroup.MaximumMembers));
        Assert.That(Assert.Throws<UaException>(() => group.AddMember(nodes[^1].NodeId))!.StatusCode, Is.EqualTo(UaStatusCodes.BadResourceUnavailable));
        Assert.That(group.GetMemberIds(), Does.Not.Contain(nodes[^1].NodeId));
        Assert.That(group.RemoveMember(nodes[0].NodeId), Is.True);
        Assert.That(group.AddMember(nodes[^1].NodeId), Is.True);
        var actual = group.GetMemberIds();
        Assert.That(actual, Has.Length.EqualTo(UaAlarmGroup.MaximumMembers));
        Assert.That(actual, Does.Contain(nodes[^1].NodeId).And.Not.Contain(nodes[0].NodeId));
    }
}
