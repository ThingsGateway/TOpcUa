using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.QuickStart;

/// <summary>标准告警指标自动观察宿主告警，经真实TCP读取计数、分钟区间及重新告警峰值，并通过源生成客户端复位。</summary>
internal static class SampleAlarmMetrics
{
    /// <summary>指标由真实状态报告驱动，不创建轮询器；短例子只观察尚未完成的分钟周期，不用等待或加速时钟伪造速率。</summary>
    internal static async Task RunAsync(string endpoint, CancellationToken cancellationToken)
    {
        await using var server = new UaServer("urn:example:alarm-metrics");
        var metrics = server.Conditions.CreateMetrics(new UaAlarmMetricsOptions
        {
            NodeId = new("PlantAlarmMetrics", 1),
            Name = "PlantAlarmMetrics",
            Rate = 1
        });
        var alarm = server.Conditions.Create(new UaConditionOptions { NodeId = new("PumpTrip", 1), Name = "PumpTrip" });
        alarm.SetActive(true);
        alarm.ProcessReAlarm();
        alarm.ProcessReAlarm();
        alarm.SetActive(false);
        alarm.SetActive(true);
        await server.StartAsync(endpoint, cancellationToken);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, cancellationToken);
        await client.OpenSessionAsync(cancellationToken);
        var count = await ReadAsync(client, metrics.NodeId, cancellationToken, "AlarmCount");
        var repeat = await ReadAsync(client, metrics.NodeId, cancellationToken, "MaximumReAlarmCount");
        var rate = await ReadAsync(client, metrics.NodeId, cancellationToken, "CurrentAlarmRate", "Rate");
        var current = await ReadAsync(client, metrics.NodeId, cancellationToken, "CurrentAlarmRate");
        if (count.GetUInt32() != 2 || repeat.GetUInt32() != 2 || rate.GetUInt16() != 1 || current.GetDouble() != 0)
            throw new InvalidOperationException("The standard alarm metrics did not preserve their count, peak or complete-minute contract.");
        await new UaConditionClient(client).ResetMetricsAsync(metrics.NodeId, cancellationToken);
        var reset = await ReadAsync(client, metrics.NodeId, cancellationToken, "AlarmCount");
        var duration = await ReadAsync(client, metrics.NodeId, cancellationToken, "MaximumActiveState");
        if (reset.GetUInt32() != 0 || !alarm.Current.Active || alarm.Current.Acked || duration.GetDouble() < 0)
            throw new InvalidOperationException("Metrics Reset changed the alarm or failed to rebase the statistics.");
        alarm.SetActive(false);
        alarm.SetActive(true);
        if ((await ReadAsync(client, metrics.NodeId, cancellationToken, "AlarmCount")).GetUInt32() != 1)
            throw new InvalidOperationException("The metrics did not accept the next real activation after Reset.");
        Console.WriteLine("PASS: standard alarm metrics, complete-minute metadata, activation counts, re-alarm peak, generated TCP Reset and unchanged alarm ownership.");
    }

    /// <summary>消费者按标准浏览名经TCP解析路径，不依赖宿主私有字段编号；每层协议状态均须成功。</summary>
    private static async Task<UaVariant> ReadAsync(UaClient client, UaNodeId root, CancellationToken token, params string[] path)
    {
        var translated = await client.TranslateBrowsePathsToNodeIdsAsync(new TranslateBrowsePathsToNodeIdsRequest
        {
            BrowsePaths = new[]
        {
            new BrowsePath { StartingNode = root, RelativePath = new RelativePath { Elements = path.Select(name => new RelativePathElement
                { ReferenceTypeId = UaNodeIds.HierarchicalReferences, IncludeSubtypes = true, TargetName = new UaQualifiedName(0, name) }).ToArray() } }
        }
        }, token);
        if (translated.Results is not { Length: 1 } || translated.Results[0].StatusCode != UaStatusCodes.Good || translated.Results[0].Targets is not { Length: 1 })
            throw new InvalidOperationException("The standard metric browse path could not be resolved.");
        var read = await client.ReadAsync(new ReadRequest
        {
            NodesToRead = new[] { new ReadValueId
            { NodeId = translated.Results[0].Targets![0].TargetId.NodeId, AttributeId = UaAttributeIds.Value } }
        }, token);
        if (read.Results is not { Length: 1 } || read.Results[0].StatusCode != UaStatusCodes.Good || read.Results[0].Value is not { } value)
            throw new InvalidOperationException("The standard metric did not return a successful typed value.");
        return value;
    }
}
