using System;

namespace TGateway.OpcUa;

/// <summary>
/// 将单条消息、变长字段、数组与递归深度的成本限制在可配置上限内。
/// </summary>
public sealed class UaEncodingLimits
{
    /// <summary>
    /// 有意义的 Binary 消息预算下限，与传输固定头的最短字节数保持一致。
    /// </summary>
    internal const int MinimumMessageLength = 8;

    /// <summary>
    /// 共享的不可变缺省配额，不按每条消息重新分配。
    /// </summary>
    public static UaEncodingLimits Default { get; } = new();

    /// <summary>
    /// 单条编码消息的最大字节数。
    /// </summary>
    public int MaxMessageLength { get; }

    /// <summary>
    /// 单个字符串或字节串的最大字节数。
    /// </summary>
    public int MaxByteStringLength { get; }

    /// <summary>
    /// 单个数组允许的最大元素数。
    /// </summary>
    public int MaxArrayLength { get; }

    /// <summary>
    /// 结构、Variant 和诊断嵌套的最大深度。
    /// </summary>
    public int MaxDepth { get; }

    /// <summary>
    /// 在连接建立前验证配额，避免负值和超出消息预算的局部上限。
    /// </summary>
    public UaEncodingLimits(int maxMessageLength = 64 * 1024 * 1024, int maxByteStringLength = 16 * 1024 * 1024,
        int maxArrayLength = 1_000_000, int maxDepth = 100)
    {
        if (maxMessageLength < MinimumMessageLength || maxByteStringLength < 0 || maxByteStringLength > maxMessageLength || maxArrayLength < 0 || maxDepth < 1)
            throw new ArgumentOutOfRangeException(nameof(maxMessageLength), "Invalid UA encoding quotas.");
        MaxMessageLength = maxMessageLength;
        MaxByteStringLength = maxByteStringLength;
        MaxArrayLength = maxArrayLength;
        MaxDepth = maxDepth;
    }
}
