using System;

namespace TGateway.OpcUa.Verification;

/// <summary>
/// 证书验收独占的固定时钟，让生效、失效和 CRL 截止边界具有明确的同一时刻。
/// </summary>
internal sealed class CertificateClock(DateTimeOffset now) : TimeProvider
{
    /// <summary>
    /// 验收仅固定 UTC 时间，不改变平台时间、全局状态或产品内部成员。
    /// </summary>
    public override DateTimeOffset GetUtcNow()
    {
        return now;
    }
}
