using System;
using System.Buffers;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 二进制服务在发送完成前独占读取结果租约，公共读取和文本编码仍返回普通独占数组。
/// </summary>
internal sealed class UaPooledReadResponse : ReadResponse, IDisposable
{
    /// <summary>
    /// 每档最多保留一个已清空数组，容量以服务操作上限封顶，避免按连接累计闲置结果。
    /// </summary>
    private static readonly ArrayPool<UaDataValue> Pool = ArrayPool<UaDataValue>.Create(UaServerConnection.MaximumServiceOperations, 1);

    /// <summary>
    /// 当前响应的独占数组，释放后不再保留值正文或租赁容量。
    /// </summary>
    private UaDataValue[]? _buffer;

    /// <summary>
    /// 实际操作项数独立于池容量，编码不发送尾部未使用元素。
    /// </summary>
    private readonly int _count;

    /// <summary>
    /// 只由服务执行器在准入成功后创建，结果租约随该次发送成功、失败或取消共同结束。
    /// </summary>
    internal UaPooledReadResponse(int count)
    {
        _count = count;
        _buffer = Pool.Rent(count);
    }

    /// <summary>
    /// 服务读取阶段写入实际项，外部响应模型不发布这个可复用数组。
    /// </summary>
    internal UaDataValue[] Buffer => _buffer!;

    /// <summary>
    /// 头与结果仍由协议声明生成的编码器写出，只借用实际操作区间。
    /// </summary>
    public override void Encode(ref UaBinaryWriter writer)
    {
        ObjectDisposedException.ThrowIf(_buffer == null, this);
        UaProtocolCodec.WriteReadResponseSequence(ref writer, ResponseHeader, _count, index => Buffer[index],
            DiagnosticInfos?.Length ?? -1, index => DiagnosticInfos![index]);
    }

    /// <summary>
    /// 发送退出时清除全部元素后归还，重复清理不会再次归还同一数组。
    /// </summary>
    public void Dispose()
    {
        var buffer = _buffer;
        _buffer = null;
        if (buffer != null) Pool.Return(buffer, clearArray: true);
    }
}
