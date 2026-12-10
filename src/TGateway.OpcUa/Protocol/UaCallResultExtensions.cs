using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>校验方法回执中与输入参数逐项对应的状态和诊断数量。</summary>
internal static class UaCallResultExtensions
{
    /// <summary>缺省或空数组合法，返回的逐项状态与诊断必须覆盖全部输入。</summary>
    internal static bool MatchesInputCount(this CallMethodResult result, int count)
        => (result.InputArgumentResults is not { Length: > 0 } statuses || statuses.Length == count)
            && (result.InputArgumentDiagnosticInfos is not { Length: > 0 } diagnostics || diagnostics.Length == count);
}
