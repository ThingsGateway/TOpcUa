using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.QuickStart;

/// <summary>独立运行证书、信任列表、偏差及声音告警，使用真实TCP方法和浏览读取验证标准字段与宿主评估入口。</summary>
internal static class SampleAlarmTypes
{
    /// <summary>宿主提供证书及设备数据并主动评估；方法失败或字段不匹配直接使例子返回非零退出码。</summary>
    internal static async Task RunAsync(string endpoint, CancellationToken cancellationToken)
    {
        await using var server = new UaServer("urn:example:alarm-types");
        var now = server.TimeProvider.GetUtcNow().UtcDateTime;
        var targetId = new UaNodeId("ActuatorTarget", 1);
        const double targetValue = 1;
        server.AddressSpace.AddNode(new UaNode(targetId, NodeClass.Variable, new UaQualifiedName(1, "ActuatorTarget"), new UaLocalizedText("Actuator target"),
            UaNodeIds.Double, new UaDataValue(UaVariant.FromDouble(targetValue)), typeDefinition: UaNodeIds.BaseDataVariableType));
        server.AddressSpace.AddReference(UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, targetId);
        var certificate = server.Conditions.Create(new UaConditionOptions
        {
            NodeId = new("CertificateExpiry", 1),
            Name = "CertificateExpiry",
            EventType = UaNodeIds.CertificateExpirationAlarmType,
            ConditionClassId = UaNodeIds.SystemConditionClassType,
            CertificateAlarm = new UaCertificateAlarmOptions
            {
                ExpirationDate = now.AddDays(1),
                ExpirationLimit = TimeSpan.FromDays(2),
                Certificate = new byte[] { 1, 2, 3 }
            },
            AudibleSound = new UaAlarmSound { Data = new byte[] { 5, 7, 9 }, ListId = "system", AgencyId = "host", VersionId = "v1" },
            OnDelay = TimeSpan.FromMilliseconds(500),
            OffDelay = TimeSpan.FromMilliseconds(250)
        });
        var discrepancy = server.Conditions.Create(new UaConditionOptions
        {
            NodeId = new("ActuatorDiscrepancy", 1),
            Name = "ActuatorDiscrepancy",
            EventType = UaNodeIds.DiscrepancyAlarmType,
            ConditionClassId = UaNodeIds.MaintenanceConditionClassType,
            DiscrepancyAlarm = new UaDiscrepancyAlarmOptions { TargetValueNode = targetId, ExpectedTime = TimeSpan.Zero, Tolerance = 0.25 }
        });
        var trustListMetadata = new UaTrustListAlarmOptions
        {
            TrustListId = new UaNodeId("ApplicationTrustList", 1),
            LastUpdateTime = now.AddMinutes(-2),
            UpdateFrequency = TimeSpan.FromMinutes(1)
        };
        var trustList = server.Conditions.Create(new UaConditionOptions
        {
            NodeId = new("TrustListOutOfDate", 1),
            Name = "TrustListOutOfDate",
            EventType = UaNodeIds.TrustListOutOfDateAlarmType,
            TrustListAlarm = trustListMetadata
        });
        if (!certificate.EvaluateCertificate().Active || !discrepancy.EvaluateDiscrepancy(0, targetValue).Active || !trustList.EvaluateTrustList().Active)
            throw new InvalidOperationException("The host evaluations did not activate the expected alarm types.");
        await server.StartAsync(endpoint, cancellationToken);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, cancellationToken);
        await client.OpenSessionAsync(cancellationToken);
        var methods = new UaConditionClient(client);
        await methods.SilenceAsync(certificate.NodeId, cancellationToken);
        if (!(await ReadAsync(client, certificate.NodeId, cancellationToken, "SilenceState", "Id")).GetBoolean())
            throw new InvalidOperationException("The TCP silence method did not update the standard state.");
        certificate.UpdateAudibleState(true, new byte[] { 2, 4 });
        if ((await ReadAsync(client, certificate.NodeId, cancellationToken, "SilenceState", "Id")).GetBoolean()
            || (await ReadAsync(client, certificate.NodeId, cancellationToken, "AudibleSound")).Value is not byte[] sound
            || !sound.AsSpan().SequenceEqual(new byte[] { 2, 4 }))
            throw new InvalidOperationException("The updated sound or resumed audible state did not round-trip.");
        if ((await ReadAsync(client, certificate.NodeId, cancellationToken, "AudibleSound", "ListId")).Value as string != "system"
            || (await ReadAsync(client, certificate.NodeId, cancellationToken, "OnDelay")).GetDouble() != 500
            || (await ReadAsync(client, discrepancy.NodeId, cancellationToken, "Tolerance")).GetDouble() != 0.25)
            throw new InvalidOperationException("The typed alarm metadata did not round-trip.");
        if ((await ReadAsync(client, trustList.NodeId, cancellationToken, "TrustListId")).Value is not UaNodeId actualTrustList || actualTrustList != trustListMetadata.TrustListId
            || (await ReadAsync(client, trustList.NodeId, cancellationToken, "LastUpdateTime")).GetDateTime() != trustListMetadata.LastUpdateTime
            || (await ReadAsync(client, trustList.NodeId, cancellationToken, "UpdateFrequency")).GetDouble() != trustListMetadata.UpdateFrequency.TotalMilliseconds)
            throw new InvalidOperationException("The trust list alarm metadata did not round-trip.");
        trustList.UpdateTrustList(trustListMetadata with { LastUpdateTime = server.TimeProvider.GetUtcNow().UtcDateTime });
        if ((await ReadAsync(client, trustList.NodeId, cancellationToken, "ActiveState", "Id")).GetBoolean())
            throw new InvalidOperationException("Updating the trust list did not immediately clear the stale input.");
        certificate.UpdateCertificate(new UaCertificateAlarmOptions { ExpirationDate = now.AddDays(90), ExpirationLimit = TimeSpan.FromDays(1), Certificate = new byte[] { 8 } });
        if (certificate.EvaluateCertificate().Active || discrepancy.EvaluateDiscrepancy(1, targetValue).Active)
            throw new InvalidOperationException("The repaired host inputs did not clear the active alarm states.");
        Console.WriteLine("Certificate, trust list and discrepancy alarms, immediate trust list recovery, audible state, source metadata and delay fields: verified.");
    }

    /// <summary>标准限定路径通过Translate服务解析，例子不依赖服务器内部节点编号或本地地址空间读取。</summary>
    private static async Task<UaVariant> ReadAsync(UaClient client, UaNodeId root, CancellationToken cancellationToken, params string[] path)
    {
        var translated = await client.TranslateBrowsePathsToNodeIdsAsync(new TranslateBrowsePathsToNodeIdsRequest
        {
            BrowsePaths = new[] { new BrowsePath
        {
            StartingNode = root, RelativePath = new RelativePath { Elements = path.Select(name => new RelativePathElement
            {
                ReferenceTypeId = UaNodeIds.HierarchicalReferences, IncludeSubtypes = true, TargetName = new UaQualifiedName(0, name)
            }).ToArray() }
        } }
        }, cancellationToken);
        if (translated.Results is not { Length: 1 } || translated.Results[0].StatusCode != UaStatusCodes.Good || translated.Results[0].Targets is not { Length: 1 })
            throw new InvalidOperationException("A standard alarm field could not be resolved over TCP.");
        var response = await client.ReadAsync(new ReadRequest
        {
            NodesToRead = new[] { new ReadValueId
        {
            NodeId = translated.Results[0].Targets![0].TargetId.NodeId, AttributeId = UaAttributeIds.Value
        } }
        }, cancellationToken);
        if (response.Results is not { Length: 1 } || response.Results[0].StatusCode != UaStatusCodes.Good || response.Results[0].Value is not { } value)
            throw new InvalidOperationException("A standard alarm field could not be read over TCP.");
        return value;
    }
}
