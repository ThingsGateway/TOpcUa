namespace TGateway.OpcUa;

/// <summary>
/// 同条JSON消息的子读取器共用累计分配预算，切片读取不能重新获得完整配额。
/// </summary>
internal sealed class UaJsonDecodingState
{
    /// <summary>
    /// 剩余可物化的近似托管字节，只在同步解码调用链访问。
    /// </summary>
    private long _remaining;

    /// <summary>
    /// 冻结当前消息配额与身份目录。
    /// </summary>
    internal UaJsonDecodingState(UaTextEncodingContext context, UaEncodingLimits limits)
    {
        Context = context;
        Limits = limits;
        _remaining = limits.MaxMessageLength;
    }

    /// <summary>
    /// 所有子值共享原始会话URI目录。
    /// </summary>
    internal UaTextEncodingContext Context { get; }

    /// <summary>
    /// 深度、变长字段和数组限制不随切片改变。
    /// </summary>
    internal UaEncodingLimits Limits { get; }

    /// <summary>
    /// 在分配前扣减成本，异常后不允许当前读取器重新使用已消耗预算。
    /// </summary>
    internal void Claim(long bytes)
    {
        if (bytes < 0 || bytes > _remaining)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The JSON decoding allocation budget is exhausted.");
        _remaining -= bytes;
    }
}
