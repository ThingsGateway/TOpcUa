using System;

namespace TGateway.OpcUa;

/// <summary>证书到期告警的实际监测对象，证书获取、验证和调度由独立宿主拥有。</summary>
public sealed record UaCertificateAlarmOptions
{
    /// <summary>UTC到期时刻；Local会转换，Unspecified按UTC解释，不改变机器时区。</summary>
    public required DateTime ExpirationDate { get; init; }
    /// <summary>到期前的预告窗口，默认三十天，标准Duration以毫秒读取。</summary>
    public TimeSpan ExpirationLimit { get; init; } = TimeSpan.FromDays(30);
    /// <summary>受监测证书的标准或业务证书类型身份，仅作为事件元数据。</summary>
    public UaNodeId CertificateType { get; init; }
    /// <summary>受监测证书的独占二进制快照，安装和更新时复制，不借用宿主缓冲。</summary>
    public ReadOnlyMemory<byte> Certificate { get; init; }

    /// <summary>完整校验后复制，错误更新不能留下新正文与旧期限的混合状态。</summary>
    internal UaCertificateAlarmOptions Copy()
    {
        if (ExpirationLimit < TimeSpan.Zero || ExpirationLimit > TimeSpan.FromDays(365)) throw new ArgumentOutOfRangeException(nameof(ExpirationLimit));
        if (Certificate.Length > UaCondition.MaximumBinaryFieldLength)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The alarm certificate exceeds the binary field capacity.");
        var utc = ExpirationDate.Kind == DateTimeKind.Local ? ExpirationDate.ToUniversalTime() : DateTime.SpecifyKind(ExpirationDate, DateTimeKind.Utc);
        return this with { ExpirationDate = utc, Certificate = Certificate.ToArray() };
    }
}
