using System;

namespace TOpcUa;

/// <summary>请求登记保留静态类型解码器和本次等待租约，接收阶段直接交付独立模型。</summary>
internal readonly struct UaPendingResponse
{
    /// <summary>泛型适配器只创建一次委托，具体模型继续由调用方提供的静态解码器产生。</summary>
    private delegate IUaServiceResponse? ReadResponse(ref UaBinaryReader reader, uint encoding, uint handle,
        Delegate decoder, out UaException? serviceError);

    /// <summary>保存请求对应的原始解码器和不捕获请求状态的泛型入口。</summary>
    private readonly Delegate _decoder;
    private readonly ReadResponse _read;

    /// <summary>响应必须匹配登记时的服务种类和线上请求编号。</summary>
    private readonly uint _encoding, _handle;

    /// <summary>异步完成核对完整租期，超时后的迟到响应不能完成复用后的等待源。</summary>
    internal TUtility.AsyncWaitLease<UaTcpMessage> Wait { get; }

    /// <summary>按登记时的会话选取文本和正文缓存，迟到响应不能写入后继会话。</summary>
    internal UaClientSession? Session { get; }

    /// <summary>固定请求身份、解码函数和等待租约；结构直接存入连接现有的请求索引。</summary>
    private UaPendingResponse(uint encoding, uint handle, Delegate decoder, ReadResponse read,
        UaClientSession? session, TUtility.AsyncWaitLease<UaTcpMessage> wait)
    {
        _encoding = encoding;
        _handle = handle;
        _decoder = decoder;
        _read = read;
        Session = session;
        Wait = wait;
    }

    /// <summary>泛型仅在登记时确定，接收线程无需反射或为每个请求创建闭包。</summary>
    internal static UaPendingResponse Create<T>(uint encoding, uint handle, UaResponseDecoder<T> decoder,
        UaClientSession? session, TUtility.AsyncWaitLease<UaTcpMessage> wait) where T : IUaServiceResponse
        => new(encoding, handle, decoder, Decode<T>, session, wait);

    /// <summary>在输入仍有效时完成服务身份、正文和尾随字节验证。</summary>
    internal IUaServiceResponse? Read(ref UaBinaryReader reader, out UaException? serviceError)
        => _read(ref reader, _encoding, _handle, _decoder, out serviceError);

    /// <summary>恢复登记时的泛型委托，由客户端共用的校验入口返回完整响应。</summary>
    private static IUaServiceResponse? Decode<T>(ref UaBinaryReader reader, uint encoding, uint handle, Delegate decoder,
        out UaException? serviceError)
        where T : IUaServiceResponse
        => UaClient.ReadResponse(ref reader, encoding, handle, (UaResponseDecoder<T>)decoder, out serviceError);
}
