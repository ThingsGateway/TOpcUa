using System;
using System.Collections.Generic;

namespace TGateway.OpcUa;

/// <summary>有界滑动窗口中的告警激活计数，普通记录采用单调时间并顺序追加，不将窗口数量误换算为每秒速率。</summary>
public sealed class UaAlarmRateTracker
{
    /// <summary>计数及窗口读取共享短锁，外部时间提供器不执行异步工作。</summary>
    private readonly object _gate = new();
    /// <summary>正常采集以单调时钟判断期限，显式历史时刻仅在录入时映射到相同时间轴。</summary>
    private readonly TimeProvider _clock;
    /// <summary>相对起点避免时间戳频率乘法溢出，存储刻度与TimeSpan一致。</summary>
    private readonly long _origin;
    /// <summary>连续前缀淘汰不逐条移动元素，确需回收前缀时才做一次压缩。</summary>
    private readonly List<UaAlarmActivation> _activations = new();
    /// <summary>首个仍在窗口中的记录位置，前缀空间在过半或容量边界时复用。</summary>
    private int _head;
    /// <summary>自创建或Reset以来观察到的最大窗口数量，不随窗口自然滑出下降。</summary>
    private long _maximumRate;

    /// <summary>默认窗口一分钟；记录容量可设为零以明确禁用，超额时拒绝而不静默丢弃有效激活。</summary>
    public UaAlarmRateTracker(TimeSpan? windowDuration = null, TimeProvider? timeProvider = null, int maximumActivations = 1_048_576)
    {
        WindowDuration = windowDuration ?? TimeSpan.FromMinutes(1);
        if (WindowDuration <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(windowDuration));
        ArgumentOutOfRangeException.ThrowIfNegative(maximumActivations);
        MaximumActivations = maximumActivations;
        _clock = timeProvider ?? TimeProvider.System;
        _origin = _clock.GetTimestamp();
    }

    /// <summary>窗口宽度独立于采集频率，精确落在窗口起点的激活仍属于窗口。</summary>
    public TimeSpan WindowDuration { get; }
    /// <summary>当前窗口最多保留的实际激活数量，重复时刻的多次激活分别计数。</summary>
    public int MaximumActivations { get; }

    /// <summary>记录宿主当前的一次真实激活，普通路径顺序追加，不排序或建立每条记录的堆对象。</summary>
    public void RecordActivation()
    {
        lock (_gate)
        {
            var now = ElapsedTicks();
            Record(new(now, _clock.GetUtcNow().UtcDateTime), now);
        }
    }

    /// <summary>显式历史或未来时刻按录入时墙钟映射为单调相对刻度，乱序插入仍保持期限顺序；Unspecified按UTC解释。</summary>
    public void RecordActivation(DateTime time)
    {
        lock (_gate)
        {
            var now = ElapsedTicks();
            var utc = time.Kind == DateTimeKind.Local ? time.ToUniversalTime() : DateTime.SpecifyKind(time, DateTimeKind.Utc);
            var occurred = checked(now - (_clock.GetUtcNow().UtcDateTime.Ticks - utc.Ticks));
            Record(new(occurred, utc), now);
        }
    }

    /// <summary>读取时淘汰真正超出窗口的记录，无需周期定时器才能得到准确数量。</summary>
    public long CurrentAlarmRate
    {
        get { lock (_gate) { Trim(ElapsedTicks()); return _activations.Count - _head; } }
    }

    /// <summary>峰值保留到显式Reset，不因当前窗口变空而丢失历史最大数量。</summary>
    public long MaximumAlarmRate { get { lock (_gate) return _maximumRate; } }

    /// <summary>交付按单调发生顺序排列的独占数组，墙钟校正保留记录原时刻，修改结果不影响后继窗口。</summary>
    public IReadOnlyList<DateTime> GetActivationsInWindow()
    {
        lock (_gate)
        {
            Trim(ElapsedTicks());
            var result = new DateTime[_activations.Count - _head];
            for (var index = 0; index < result.Length; index++) result[index] = _activations[_head + index].Time;
            return result;
        }
    }

    /// <summary>窗口和峰值同时复位，保留数组容量供后续采集复用，不遗留旧记录引用。</summary>
    public void Reset()
    {
        lock (_gate) { _activations.Clear(); _head = 0; _maximumRate = 0; }
    }

    /// <summary>普通记录只有一次尾插；显式乱序数据用二分定位，只有这条低频路径需要移动后缀。</summary>
    private void Record(UaAlarmActivation activation, long now)
    {
        Trim(now);
        var cutoff = Cutoff(now);
        if (activation.Timestamp < cutoff) return;
        var count = _activations.Count - _head;
        if (count >= MaximumActivations) throw new UaException(UaStatusCodes.BadResourceUnavailable, "The alarm activation window capacity has been reached.");
        if (_head > 0 && _activations.Count == MaximumActivations) Compact();
        if (_activations.Count == _activations.Capacity)
            _activations.Capacity = (int)Math.Min(MaximumActivations, Math.Max(4L, (long)_activations.Capacity * 2));
        var index = _activations.Count;
        if (index > _head && activation.Timestamp < _activations[index - 1].Timestamp)
        {
            var low = _head;
            var high = index;
            while (low < high)
            {
                var middle = low + (high - low) / 2;
                if (_activations[middle].Timestamp <= activation.Timestamp) low = middle + 1;
                else high = middle;
            }
            index = low;
        }
        _activations.Insert(index, activation);
        _maximumRate = Math.Max(_maximumRate, count + 1L);
    }

    /// <summary>精确起点包含在窗口内，只有严格更老的记录退出；前缀过半时一次压缩保持摊销线性。</summary>
    private void Trim(long now)
    {
        var cutoff = Cutoff(now);
        while (_head < _activations.Count && _activations[_head].Timestamp < cutoff) _head++;
        if (_head > 0 && _head >= _activations.Count - _head) Compact();
    }

    /// <summary>相对刻度极端接近负界时将窗口下界饱和，不能因减法环绕提前丢弃有效激活。</summary>
    private long Cutoff(long now) => now < long.MinValue + WindowDuration.Ticks ? long.MinValue : now - WindowDuration.Ticks;

    /// <summary>只删除已经过期的前缀，后续追加能复用原容量。</summary>
    private void Compact()
    {
        _activations.RemoveRange(0, _head);
        _head = 0;
    }

    /// <summary>所有窗口判断沿同一单调起点换算，不依赖系统墙钟是否校正。</summary>
    private long ElapsedTicks() => _clock.GetElapsedTime(_origin, _clock.GetTimestamp()).Ticks;
}

/// <summary>激活记录使用两个内联值保存实际时刻与单调位置，不为每次采集分配独立对象。</summary>
internal readonly record struct UaAlarmActivation(long Timestamp, DateTime Time);
