using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.QuickStart;

/// <summary>现有管理员Session读取标准证书组告警，并通过标准Write配置预告窗口和目录更新频率。</summary>
internal static class SampleCertificateGroupAlarms
{
    /// <summary>所有身份来自源生成目录，窗口和频率使用毫秒Duration，不把证书或告警状态转成字符串。</summary>
    internal static async Task RunAsync(UaClient administrator, CancellationToken token)
    {
        var fields = new[] { UaCertificateGroupAlarmIds.ApplicationCertificateExpiredExpirationDate,
            UaCertificateGroupAlarmIds.ApplicationCertificateExpiredCertificateType, UaCertificateGroupAlarmIds.ApplicationCertificateExpiredCertificate,
            UaCertificateGroupAlarmIds.ApplicationTrustListOutOfDateTrustListId, UaCertificateGroupAlarmIds.ApplicationTrustListOutOfDateLastUpdateTime };
        var read = await administrator.ReadAsync(new()
        {
            TimestampsToReturn = TimestampsToReturn.Both,
            NodesToRead = fields.Select(id => new ReadValueId { NodeId = id, AttributeId = UaAttributeIds.Value }).ToArray()
        }, token);
        if (read.Results is not { Length: 5 } values || values.Any(value => value.StatusCode != UaStatusCodes.Good)
            || values[0].Value?.Type != UaBuiltInType.DateTime || values[1].Value?.Type != UaBuiltInType.NodeId
            || values[2].Value?.Value is not byte[] { Length: > 0 } || values[3].Value?.Value is not UaNodeId trust || trust != UaTrustListIds.Instance)
            throw new InvalidOperationException("The certificate group alarm inputs are incomplete.");
        var window = TimeSpan.FromDays(14).TotalMilliseconds;
        var frequency = TimeSpan.FromDays(30).TotalMilliseconds;
        var write = await administrator.WriteAsync(new()
        {
            NodesToWrite = new[] {
            Duration(UaCertificateGroupAlarmIds.ApplicationCertificateExpiredExpirationLimit, window),
            Duration(UaCertificateGroupAlarmIds.ApplicationTrustListOutOfDateUpdateFrequency, frequency) }
        }, token);
        if (write.Results is not { Length: 2 } statuses || statuses.Any(status => status != UaStatusCodes.Good))
            throw new InvalidOperationException("The certificate group alarm durations could not be configured.");
        var configured = await administrator.ReadAsync(new()
        {
            NodesToRead = new[] {
            new ReadValueId { NodeId = UaCertificateGroupAlarmIds.ApplicationCertificateExpiredExpirationLimit, AttributeId = UaAttributeIds.Value },
            new ReadValueId { NodeId = UaCertificateGroupAlarmIds.ApplicationTrustListOutOfDateUpdateFrequency, AttributeId = UaAttributeIds.Value } }
        }, token);
        if (configured.Results is not { Length: 2 } durations || durations.Any(value => value.StatusCode != UaStatusCodes.Good)
            || durations[0].Value?.GetDouble() != window || durations[1].Value?.GetDouble() != frequency)
            throw new InvalidOperationException("The configured alarm durations did not round-trip.");
        Console.WriteLine("Configured certificate warning: 14 days; TrustList refresh: 30 days. Condition events use the standard Server event subscription.");
    }

    /// <summary>标准Duration以Double毫秒写入，时间单位在调用边界显式转换。</summary>
    private static WriteValue Duration(UaNodeId id, double milliseconds)
        => new() { NodeId = id, AttributeId = UaAttributeIds.Value, Value = new(UaVariant.FromDouble(milliseconds)) };
}
