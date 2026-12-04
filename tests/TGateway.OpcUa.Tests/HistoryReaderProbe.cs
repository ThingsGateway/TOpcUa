using System;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 测试自有读取装饰器，资源释放只计一次，首读故障发生在实际快照已经准入之后。
/// </summary>
internal sealed class HistoryReaderProbe : IUaHistoryReader
{
    /// <summary>
    /// 真正提供页面的生产读取器，失败后仍须由服务释放。
    /// </summary>
    private readonly IUaHistoryReader _source;

    /// <summary>
    /// 回收通知通过普通委托完成，不通过反射读写任何业务成员。
    /// </summary>
    private Action? _release;

    /// <summary>
    /// 当前用例只让第一次 Read 发生明确协议故障。
    /// </summary>
    private bool _fail;

    /// <summary>
    /// 在真实页面已经读取后暂停一次，测试可在异步结果交付前改变业务授权。
    /// </summary>
    private Func<CancellationToken, ValueTask>? _afterRead;

    /// <summary>
    /// 保留实际生产快照预算，不让装饰器制造零字节准入。
    /// </summary>
    public long RetainedBytes => _source.RetainedBytes;

    /// <summary>
    /// 接管底层游标的释放与当前用例的单次故障设置。
    /// </summary>
    internal HistoryReaderProbe(IUaHistoryReader source, Action release, bool fail,
        Func<CancellationToken, ValueTask>? afterRead = null)
    {
        _source = source;
        _release = release;
        _fail = fail;
        _afterRead = afterRead;
    }

    /// <summary>
    /// 故障在已准入读取阶段发生，其余调用真实转发并保留取消语义。
    /// </summary>
    public async ValueTask<UaHistoryPage> ReadAsync(int maximumValues, CancellationToken cancellationToken = default)
    {
        if (_fail)
        {
            _fail = false;
            throw new UaException(UaStatusCodes.BadUnexpectedError, "The owned test provider rejected its first page.");
        }
        var page = await _source.ReadAsync(maximumValues, cancellationToken);
        var afterRead = Interlocked.Exchange(ref _afterRead, null);
        if (afterRead != null) await afterRead(cancellationToken);
        return page;
    }

    /// <summary>
    /// 双重释放不会重复累计，底层 Dispose 必须先完成才通知用例。
    /// </summary>
    public void Dispose()
    {
        var release = Interlocked.Exchange(ref _release, null);
        if (release == null) return;
        _source.Dispose();
        release();
    }
}
