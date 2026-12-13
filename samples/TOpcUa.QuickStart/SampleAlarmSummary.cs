using System;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.QuickStart;

/// <summary>标准告警汇总随宿主报告自动更新，独立客户端经真实TCP读取掩码、严重程度和历史分支计数。</summary>
internal static class SampleAlarmSummary
{
    /// <summary>演示确认旧代次、替换严重程度过滤和源生成客户端确认，不使用内部测试入口或隐藏订阅。</summary>
    internal static async Task RunAsync(string endpoint, CancellationToken cancellationToken)
    {
        await using var server = new UaServer("urn:example:alarm-summary");
        var summary = server.Conditions.CreateSummary(new UaAlarmSummaryOptions { NodeId = new("PlantAlarmSummary", 1), Name = "PlantAlarmSummary" });
        var alarm = server.Conditions.Create(new UaConditionOptions { NodeId = new("PumpTrip", 1), Name = "PumpTrip", Severity = 850 });
        var old = alarm.SetActive(true);
        alarm.SetActive(false);
        alarm.SetActive(true, severity: 400);
        await server.StartAsync(endpoint, cancellationToken);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, cancellationToken);
        await client.OpenSessionAsync(cancellationToken);
        if ((await ReadAsync(client, summary.NodeId, cancellationToken, "ActiveCount")).GetUInt32() != 1
            || (await ReadAsync(client, summary.NodeId, cancellationToken, "UnacknowledgedCount")).GetUInt32() != 2
            || (await ReadAsync(client, summary.NodeId, cancellationToken, "HighestUnackSeverity")).GetUInt16() != 850)
            throw new InvalidOperationException("The alarm summary did not preserve current activity and pending historical branches.");
        var conditions = new UaConditionClient(client);
        await conditions.AcknowledgeAsync(alarm.NodeId, old.EventId.ToArray(), new UaLocalizedText("Historical trip reviewed"), cancellationToken);
        if ((await ReadAsync(client, summary.NodeId, cancellationToken, "UnacknowledgedCount")).GetUInt32() != 1
            || (await ReadAsync(client, summary.NodeId, cancellationToken, "HighestUnackSeverity")).GetUInt16() != 400)
            throw new InvalidOperationException("Historical acknowledgement changed the current branch or retained the old severity.");
        summary.UpdateFilter(new ContentFilter
        {
            Elements = new[] { new ContentFilterElement
        {
            FilterOperator = FilterOperator.GreaterThanOrEqual, FilterOperands = new[]
            {
                UaMessageEncoding.EncodeExtension(new SimpleAttributeOperand { TypeDefinitionId = UaNodeIds.BaseEventType,
                    AttributeId = UaAttributeIds.Value, BrowsePath = new[] { new UaQualifiedName(0, "Severity") } }),
                UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = UaVariant.FromUInt16(700) })
            }
        } }
        });
        if ((await ReadAsync(client, summary.NodeId, cancellationToken, "ActiveCount")).GetUInt32() != 0)
            throw new InvalidOperationException("The committed content filter did not remove the lower-severity alarm.");
        alarm.SetActive(true, severity: 750);
        if ((await ReadAsync(client, summary.NodeId, cancellationToken, "ActiveCount")).GetUInt32() != 1)
            throw new InvalidOperationException("The summary did not accept the next event entering its content filter.");
        await conditions.AcknowledgeAsync(alarm.NodeId, alarm.Current.EventId.ToArray(), new UaLocalizedText("Current trip reviewed"), cancellationToken);
        alarm.SetActive(false);
        var root = await client.ReadAsync(new ReadRequest
        {
            NodesToRead = new[] { new ReadValueId
            { NodeId = summary.NodeId, AttributeId = UaAttributeIds.Value } }
        }, cancellationToken);
        if (root.ResponseHeader?.ServiceResult != UaStatusCodes.Good || root.Results is not { Length: 1 }
            || root.Results[0].StatusCode != UaStatusCodes.Good || root.Results[0].Value?.GetUInt16() != 0)
            throw new InvalidOperationException("The summary did not return to an empty alarm mask after completion.");
        summary.UpdateFilter(null);
        alarm.SetActive(true, severity: 300);
        if ((await ReadAsync(client, summary.NodeId, cancellationToken, "ActiveCount")).GetUInt32() != 1)
            throw new InvalidOperationException("Removing the filter did not restore the next valid alarm.");
        Console.WriteLine("PASS: standard alarm summary, typed TCP properties, independent historical acknowledgement, atomic content filters and valid successor activation.");
    }

    /// <summary>标准浏览名经TCP解析后读取，任何服务失败或缺失正文都使例子明确失败。</summary>
    private static async Task<UaVariant> ReadAsync(UaClient client, UaNodeId root, CancellationToken token, string name)
    {
        var translated = await client.TranslateBrowsePathsToNodeIdsAsync(new TranslateBrowsePathsToNodeIdsRequest
        {
            BrowsePaths = new[]
        {
            new BrowsePath { StartingNode = root, RelativePath = new RelativePath { Elements = new[] { new RelativePathElement
                { ReferenceTypeId = UaNodeIds.HasProperty, IncludeSubtypes = true, TargetName = new UaQualifiedName(0, name) } } } }
        }
        }, token);
        if (translated.ResponseHeader?.ServiceResult != UaStatusCodes.Good || translated.Results is not { Length: 1 }
            || translated.Results[0].StatusCode != UaStatusCodes.Good || translated.Results[0].Targets is not { Length: 1 })
            throw new InvalidOperationException("The standard alarm summary property could not be resolved.");
        var read = await client.ReadAsync(new ReadRequest
        {
            NodesToRead = new[] { new ReadValueId
            { NodeId = translated.Results[0].Targets![0].TargetId.NodeId, AttributeId = UaAttributeIds.Value } }
        }, token);
        if (read.ResponseHeader?.ServiceResult != UaStatusCodes.Good || read.Results is not { Length: 1 }
            || read.Results[0].StatusCode != UaStatusCodes.Good || read.Results[0].Value is not { } value)
            throw new InvalidOperationException("The standard alarm summary property did not return a successful typed value.");
        return value;
    }
}
