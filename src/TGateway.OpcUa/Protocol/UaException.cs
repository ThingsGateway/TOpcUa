using System;
using System.Diagnostics.CodeAnalysis;

namespace TGateway.OpcUa;

/// <summary>
/// 携带 UA 状态码的协议或服务异常，诊断文字使用英文。
/// </summary>
[SuppressMessage("Roslynator", "RCS1194:Implement exception constructors", Justification = "UA 协议异常必须携带状态码，通用构造函数无法建立该合同。")]
public sealed class UaException : Exception
{
    /// <summary>
    /// 可在线传递或按服务结果处理的 UA 状态码。
    /// </summary>
    public uint StatusCode { get; }

    /// <summary>错误来自完整解码并关联到本请求的服务响应；传输失败和非法响应保持为假。</summary>
    public bool IsServiceResponse { get; internal init; }

    /// <summary>
    /// 构造带状态的错误，不丢失原始故障链。
    /// </summary>
    public UaException(uint statusCode, string message, Exception? innerException = null) : base(message, innerException)
    {
        StatusCode = statusCode;
    }
}
