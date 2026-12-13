using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.QuickStart;

/// <summary>可独立运行的动态组与抑制例子，经真实TCP验证标准成员查询、首发标记及人工控制和规则来源合并。</summary>
internal static class SampleAlarmGroups
{
    /// <summary>宿主显式调用Evaluate，没有设备轮询或额外调度器；任何核对失败都由入口返回非零退出码。</summary>
    internal static async Task RunAsync(string endpoint, CancellationToken cancellationToken)
    {
        await using var server = new UaServer("urn:example:alarm-groups");
        var master = server.Conditions.Create(new UaConditionOptions { NodeId = new("MasterTrip", 1), Name = "MasterTrip" });
        var follower = server.Conditions.Create(new UaConditionOptions { NodeId = new("MotorTemperature", 1), Name = "MotorTemperature" });
        var maintenance = server.Conditions.CreateGroup(new UaAlarmGroupOptions
        {
            NodeId = new("MaintenanceAlarms", 1),
            Name = "MaintenanceAlarms",
            TypeDefinition = UaNodeIds.AlarmSuppressionGroupType
        });
        maintenance.AddMember(follower);
        master.FirstInGroup.AddMember(follower);
        var maintenanceActive = true;
        using var rules = new UaAlarmSuppressionEngine(server.Conditions);
        rules.RegisterSuppressionGroup(maintenance, () => maintenanceActive);
        rules.RegisterFirstInGroupAlarm(master);
        rules.Evaluate();
        if (!follower.Current.Suppressed) throw new InvalidOperationException("The initial maintenance source did not suppress its member.");
        var tracker = new UaAlarmRateTracker(TimeSpan.FromMinutes(1), server.TimeProvider);
        master.SetActive(true);
        tracker.RecordActivation();
        rules.Evaluate();
        var firstGroupId = master.FirstInGroup.NodeId;
        await server.StartAsync(endpoint, cancellationToken);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, cancellationToken);
        await client.OpenSessionAsync(cancellationToken);
        var methods = new UaConditionClient(client);
        var memberships = (await methods.GetGroupMembershipsAsync(follower.NodeId, cancellationToken)).ToArray();
        if (memberships.Length != 2 || !memberships.Contains(maintenance.NodeId) || !memberships.Contains(firstGroupId))
            throw new InvalidOperationException("The TCP membership query lost a dynamic alarm group.");
        var path = new BrowsePath
        {
            StartingNode = master.NodeId,
            RelativePath = new RelativePath
            {
                Elements = new[] { new RelativePathElement
        {
            ReferenceTypeId = UaNodeIds.HasComponent, IncludeSubtypes = true, TargetName = new UaQualifiedName(0, "FirstInGroupFlag")
        } }
            }
        };
        var resolved = await client.TranslateBrowsePathsToNodeIdsAsync(new TranslateBrowsePathsToNodeIdsRequest { BrowsePaths = new[] { path } }, cancellationToken);
        if (resolved.Results is not { Length: 1 } || resolved.Results[0].StatusCode != UaStatusCodes.Good || resolved.Results[0].Targets is not { Length: 1 })
            throw new InvalidOperationException("The first-in-group flag could not be resolved.");
        var flag = await client.ReadAsync(new ReadRequest
        {
            NodesToRead = new[] { new ReadValueId
        {
            NodeId = resolved.Results[0].Targets![0].TargetId.NodeId, AttributeId = UaAttributeIds.Value
        } }
        }, cancellationToken);
        if (flag.Results is not { Length: 1 } || flag.Results[0].StatusCode != UaStatusCodes.Good || flag.Results[0].Value?.GetBoolean() != true)
            throw new InvalidOperationException("The TCP first-in-group flag did not reflect the active master alarm.");
        maintenanceActive = false;
        var beforeHandoff = follower.Current.EventId.ToArray();
        rules.Evaluate();
        if (!follower.Current.Suppressed || !beforeHandoff.AsSpan().SequenceEqual(follower.Current.EventId.Span))
            throw new InvalidOperationException("A source handoff changed the effective suppression edge.");
        await methods.UnsuppressAsync(follower.NodeId, cancellationToken);
        if (!follower.Current.Suppressed) throw new InvalidOperationException("Manual control cleared an independent rule contribution.");
        master.SetActive(false);
        rules.Evaluate();
        if (follower.Current.Suppressed) throw new InvalidOperationException("The final rule source did not release suppression.");
        maintenance.RemoveMember(follower.NodeId);
        if (!(await methods.GetGroupMembershipsAsync(follower.NodeId, cancellationToken)).Span.SequenceEqual(new[] { firstGroupId }))
            throw new InvalidOperationException("The TCP membership query retained a removed group.");
        if (tracker.CurrentAlarmRate != 1 || tracker.MaximumAlarmRate != 1)
            throw new InvalidOperationException("The activation window did not preserve its exact count.");
        tracker.Reset();
        if (tracker.CurrentAlarmRate != 0 || tracker.MaximumAlarmRate != 0) throw new InvalidOperationException("The activation window did not reset.");
        Console.WriteLine("PASS: dynamic alarm groups, generated membership calls, suppression source handoff, first-in-group metadata, manual control and activation counts over TCP.");
    }
}
