using System;
using System.Text.Json.Serialization;

namespace TGateway.OpcUa;

/// <summary>显式限制客户端完整请求数量和待发送正文；业务与控制请求分别保留有限资格。</summary>
public sealed record UaClientRequestLimits
{
    /// <summary>业务请求从编码前至响应、取消及最终清理最多同时保留的数量，超额请求立即拒绝。</summary>
    public required int MaximumPendingRequests { get; init; }

    /// <summary>业务请求未发送完的 Binary 逻辑正文预留总量；编码完成收窄到实际长度，不包含缓冲容量余量或安全帧。</summary>
    public required long MaximumPendingBodyBytes { get; init; }

    /// <summary>OpenSecureChannel 与 Cancel 各自的独立请求数量，取消占满时仍保留有限续期资格。</summary>
    public required int MaximumControlRequestsPerKind { get; init; }

    /// <summary>OpenSecureChannel 与 Cancel 各自的 Binary 正文预留总量，两个类别分别计费并在发送结束后归还。</summary>
    public required long MaximumControlBodyBytesPerKind { get; init; }

    /// <summary>连接建立前验证显式预算，不根据宿主负载猜测或修订调用方配置。</summary>
    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(MaximumPendingRequests, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaximumControlRequestsPerKind, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaximumPendingBodyBytes, UaEncodingLimits.MinimumMessageLength);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaximumControlBodyBytesPerKind, UaEncodingLimits.MinimumMessageLength);
    }
}

/// <summary>请求资格按实际控制职责划分，取消中的续期不能等待自己已占用的同类额度。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<UaClientRequestKind>))]
internal enum UaClientRequestKind
{
    /// <summary>普通服务包含会话建立、关闭及显式Session和Sessionless业务。</summary>
    Service,
    /// <summary>取消请求可以触发通道续期，但不借用开通请求的资格。</summary>
    Cancel,
    /// <summary>通道初次开通和续期共用独立有限资格。</summary>
    Open
}
