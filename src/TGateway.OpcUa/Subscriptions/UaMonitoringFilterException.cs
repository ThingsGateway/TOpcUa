using System;
using System.Diagnostics.CodeAnalysis;

namespace TGateway.OpcUa;

/// <summary>
/// 将失败过滤器的逐子句诊断传回创建或修改结果，不丢失失败正文，也不改变通用协议异常合同。
/// </summary>
[SuppressMessage("Roslynator", "RCS1194:Implement exception constructors", Justification = "监控过滤失败必须同时携带状态码和过滤诊断结果。")]
internal sealed class UaMonitoringFilterException : Exception
{
    /// <summary>
    /// 监控项级别的失败状态。
    /// </summary>
    internal uint StatusCode { get; }
    /// <summary>
    /// 已使用生成编码器固定的过滤诊断正文。
    /// </summary>
    internal UaExtensionObject Result { get; }
    /// <summary>
    /// 异常仅在参数配置失败时产生，事件热路径不使用异常进行分支判断。
    /// </summary>
    internal UaMonitoringFilterException(uint statusCode, UaExtensionObject result) : base("The monitoring filter is invalid.")
    {
        StatusCode = statusCode;
        Result = result;
    }
}
