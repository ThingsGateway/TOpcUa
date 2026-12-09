using System;

namespace TGateway.OpcUa.PerformanceLauncher;

/// <summary>为数据值批量负载准备品质、双时标和皮秒输入。</summary>
internal sealed partial class DataValueBenchmarks
{
    /// <summary>输入分布和每次操作的数组长度保持原始参数定义。</summary>
    internal void Prepare()
    {
        _values = new UaDataValue[ValueCount];
        for (var index = 0; index < ValueCount; index++)
        {
            var source = DateTime.UnixEpoch.AddTicks(index * 1234567L);
            _values[index] = new UaDataValue(new UaVariant(UaBuiltInType.UInt64, ulong.MaxValue - (uint)index),
                index % 2 == 0 ? UaStatusCodes.Good : UaStatusCodes.Uncertain, source, source.AddTicks(7), 123, 456);
        }
        _encoded = FoundationEncode().ToArray();
    }
}
