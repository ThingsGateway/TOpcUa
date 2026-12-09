using System;
using System.Diagnostics.CodeAnalysis;

namespace TGateway.OpcUa;

/// <summary>保留格式异常处理方式，并提供不依赖语言文本的节点解析失败原因。</summary>
[SuppressMessage("Roslynator", "RCS1194:Implement exception constructors", Justification = "节点解析异常必须携带稳定原因，通用构造函数不能建立该合同。")]
public sealed class UaNodeIdParseException : FormatException
{
    /// <summary>导致本次节点文本被拒绝的原因。</summary>
    public UaNodeIdParseError Error { get; }

    /// <summary>保存明确的失败原因、英文诊断与可选的底层格式异常。</summary>
    public UaNodeIdParseException(UaNodeIdParseError error, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Error = error;
    }
}
