using System;
using System.Runtime.CompilerServices;
using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 保留值、品质、双时标和皮秒；通过独立存在编码避免可空结构在批量数组中重复占位。
/// </summary>
public readonly record struct UaDataValue
{
    /// <summary>按读取或监控请求裁剪时标，同时清除对应的皮秒部分。</summary>
    internal UaDataValue WithTimestamps(TimestampsToReturn timestamps) => timestamps switch
    {
        TimestampsToReturn.Server => this with { SourceTimestamp = null, SourcePicoseconds = 0 },
        TimestampsToReturn.Source => this with { ServerTimestamp = null, ServerPicoseconds = 0 },
        TimestampsToReturn.Neither => this with { SourceTimestamp = null, SourcePicoseconds = 0, ServerTimestamp = null, ServerPicoseconds = 0 },
        _ => this
    };

    /// <summary>
    /// 一百纳秒内的额外十皮秒分辨率上限，编码拒绝超额值，解码按规范饱和。
    /// </summary>
    public const ushort MaximumPicoseconds = 9999;

    /// <summary>
    /// 默认 Variant 表示缺失，存在的空 Variant 使用共享标记，其他值不需要额外存在字段。
    /// </summary>
    private readonly UaVariant _value;

    /// <summary>
    /// 原始 DateTime 位加一后保存；零表示缺失，合法最小时间仍有自己的非零编码。
    /// </summary>
    private readonly long _sourceTimestamp;

    /// <summary>
    /// 服务时间独立保存存在状态与原始 Kind 位，不依赖当前时区进行还原。
    /// </summary>
    private readonly long _serverTimestamp;

    /// <summary>
    /// 保持原有参数顺序、命名与缺省值，构造时不丢弃尚待编码边界校验的皮秒值。
    /// </summary>
    public UaDataValue(UaVariant? Value, uint StatusCode = UaStatusCodes.Good, DateTime? SourceTimestamp = null,
        DateTime? ServerTimestamp = null, ushort SourcePicoseconds = 0, ushort ServerPicoseconds = 0)
    {
        _value = Value?.WithPresence() ?? default;
        _sourceTimestamp = EncodeTimestamp(SourceTimestamp);
        _serverTimestamp = EncodeTimestamp(ServerTimestamp);
        this.StatusCode = StatusCode;
        this.SourcePicoseconds = SourcePicoseconds;
        this.ServerPicoseconds = ServerPicoseconds;
    }

    /// <summary>
    /// 缺失值与存在的空 Variant 分别返回 null 和空值；init 用于不可变记录复制。
    /// </summary>
    public UaVariant? Value
    {
        get => _value.HasStoredValue ? _value : null;
        init => _value = value?.WithPresence() ?? default;
    }

    /// <summary>
    /// 完整品质位保留为无符号状态，编码时仅 Good 可省略。
    /// </summary>
    public uint StatusCode { get; init; }

    /// <summary>
    /// 源时标保留百纳秒精度、Kind 和独立缺失状态。
    /// </summary>
    public DateTime? SourceTimestamp
    {
        get => DecodeTimestamp(_sourceTimestamp);
        init => _sourceTimestamp = EncodeTimestamp(value);
    }

    /// <summary>
    /// 服务时标独立于源时标保存，复制任一时标不会改变另一个字段。
    /// </summary>
    public DateTime? ServerTimestamp
    {
        get => DecodeTimestamp(_serverTimestamp);
        init => _serverTimestamp = EncodeTimestamp(value);
    }

    /// <summary>
    /// 源时标的额外皮秒数；有效范围和时标依附关系由 Binary 边界校验。
    /// </summary>
    public ushort SourcePicoseconds { get; init; }

    /// <summary>
    /// 服务时标的额外皮秒数；内存表示保留全部 UInt16 输入用于后续校验。
    /// </summary>
    public ushort ServerPicoseconds { get; init; }

    /// <summary>
    /// 无效全一 DateTime 位模式留作缺失哨兵，位转换保留 Local 的歧义标记且不触发时区转换。
    /// </summary>
    private static long EncodeTimestamp(DateTime? value) => value is { } timestamp
        ? unchecked(Unsafe.BitCast<DateTime, long>(timestamp) + 1) : 0;

    /// <summary>
    /// 将存在的原始时间恢复为同一 DateTime 值；默认零存储只产生缺失字段。
    /// </summary>
    private static DateTime? DecodeTimestamp(long value) => value == 0 ? null
        : Unsafe.BitCast<long, DateTime>(unchecked(value - 1));

    /// <summary>
    /// 保留完整位置解构入口，所有可空字段仍以公开的独立存在状态返回。
    /// </summary>
    public void Deconstruct(out UaVariant? Value, out uint StatusCode, out DateTime? SourceTimestamp,
        out DateTime? ServerTimestamp, out ushort SourcePicoseconds, out ushort ServerPicoseconds)
    {
        Value = this.Value;
        StatusCode = this.StatusCode;
        SourceTimestamp = this.SourceTimestamp;
        ServerTimestamp = this.ServerTimestamp;
        SourcePicoseconds = this.SourcePicoseconds;
        ServerPicoseconds = this.ServerPicoseconds;
    }

    /// <summary>
    /// 对公开值比较而非原始存在编码，时间相等性遵循 DateTime 忽略 Kind 的原有规则。
    /// </summary>
    public bool Equals(UaDataValue other) => Nullable.Equals(Value, other.Value) && StatusCode == other.StatusCode
        && Nullable.Equals(SourceTimestamp, other.SourceTimestamp) && Nullable.Equals(ServerTimestamp, other.ServerTimestamp)
        && SourcePicoseconds == other.SourcePicoseconds && ServerPicoseconds == other.ServerPicoseconds;

    /// <summary>
    /// 与公开值相等性一致，避免同刻不同时区标签导致相等对象落入不同哈希桶。
    /// </summary>
    public override int GetHashCode() => HashCode.Combine(Value, StatusCode, SourceTimestamp, ServerTimestamp,
        SourcePicoseconds, ServerPicoseconds);
}
