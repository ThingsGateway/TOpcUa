using System;
using System.Numerics;
using System.Threading;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 二进制服务在发送完成前独占读取结果租约，公共读取和文本编码仍返回普通独占数组。
/// </summary>
internal sealed class UaPooledReadResponse : ReadResponse, IDisposable
{
    /// <summary>
    /// 每个二次幂区间只保留一个已清空数组，未命中时按实际项数分配，不扩大并发请求的存储。
    /// </summary>
    private static readonly UaDataValue[]?[] Buffers = new UaDataValue[
        BitOperations.Log2(BitOperations.RoundUpToPowerOf2(UaServerConnection.MaximumServiceOperations)) + 1][];

    /// <summary>所属缓存区间固定于构造时，空结果及超出服务上限的内部结果不进入缓存。</summary>
    private readonly int _slot;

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
        _slot = count > 0 && count <= UaServerConnection.MaximumServiceOperations
            ? BitOperations.Log2(BitOperations.RoundUpToPowerOf2((uint)count)) : -1;
        var buffer = _slot < 0 ? null : Interlocked.Exchange(ref Buffers[_slot], null);
        _buffer = buffer != null && buffer.Length >= count ? buffer : new UaDataValue[count];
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
        UaProtocolCodec.WriteReadResponseSequence(ref writer, this, ResponseHeader, _count,
            static (response, index) => response.Buffer[index],
            DiagnosticInfos?.Length ?? -1, static (response, index) => response.DiagnosticInfos![index]);
    }

    /// <summary>
    /// 发送退出时清除全部元素后归还，重复清理不会再次归还同一数组。
    /// </summary>
    public void Dispose()
    {
        var buffer = _buffer;
        _buffer = null;
        if (buffer == null) return;
        Array.Clear(buffer);
        if (_slot >= 0) Interlocked.CompareExchange(ref Buffers[_slot], buffer, null);
    }
}
