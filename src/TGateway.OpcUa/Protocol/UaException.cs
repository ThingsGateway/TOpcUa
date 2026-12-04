using System;

namespace TGateway.OpcUa;

/// <summary>
/// 携带 UA 状态码的协议或服务异常，诊断文字使用英文。
/// </summary>
public sealed class UaException : Exception
{
    /// <summary>
    /// 可在线传递或按服务结果处理的 UA 状态码。
    /// </summary>
    public uint StatusCode { get; }

    /// <summary>
    /// 构造带状态的错误，不丢失原始故障链。
    /// </summary>
    public UaException(uint statusCode, string message, Exception? innerException = null) : base(message, innerException)
    {
        StatusCode = statusCode;
    }
}
