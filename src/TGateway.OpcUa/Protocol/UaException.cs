using System;
using System.Diagnostics.CodeAnalysis;

namespace TGateway.OpcUa;

/// <summary>
/// 报告 OPC UA 协议或服务失败，调用方可通过 <see cref="StatusCode"/> 识别原因。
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
    /// 保存 UA 状态码、诊断消息和引发错误的底层异常。
    /// </summary>
    public UaException(uint statusCode, string message, Exception? innerException = null) : base(message, innerException)
    {
        StatusCode = statusCode;
    }
}
