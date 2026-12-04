using System;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>程序控制使用普通标准Call，借用调用者拥有的传输与会话，五种入口由源生成器提供。</summary>
public sealed partial class UaProgramClient
{
    /// <summary>借用已激活会话，不接管连接或程序实例的生命周期。</summary>
    private readonly IUaServiceTransport _transport;

    /// <summary>支持连接恢复后重新绑定同一个程序身份，不创建隐藏会话。</summary>
    public UaProgramClient(IUaServiceTransport transport)
    {
        ArgumentNullException.ThrowIfNull(transport);
        _transport = transport;
    }

    /// <summary>标准方法身份由服务器解析到实例签名；同时验证服务、单项及逐参数状态，保留厂商扩展输出。</summary>
    private async ValueTask<CallMethodResult> InvokeAsync(UaNodeId program, UaNodeId method, UaVariant[]? inputs, CancellationToken cancellationToken)
    {
        if (program.IsNull) throw new ArgumentException("A program instance identity is required.", nameof(program));
        cancellationToken.ThrowIfCancellationRequested();
        var response = await _transport.CallAsync(new CallRequest { MethodsToCall = new[] {
            new CallMethodRequest { ObjectId = program, MethodId = method, InputArguments = inputs } } }, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (response.ResponseHeader == null) throw InvalidResponse();
        RequireGood(response.ResponseHeader.ServiceResult);
        if (response.Results is not { Length: 1 } || response.Results[0] is not { } result) throw InvalidResponse();
        RequireGood(result.StatusCode);
        var supplied = inputs?.Length ?? 0;
        if (result.InputArgumentResults is { Length: > 0 } statuses && statuses.Length != supplied
            || result.InputArgumentDiagnosticInfos is { Length: > 0 } diagnostics && diagnostics.Length != supplied) throw InvalidResponse();
        if (result.InputArgumentResults != null) foreach (var status in result.InputArgumentResults) RequireGood(status);
        return result;
    }

    /// <summary>服务或方法拒绝保持原状态码，不把失败转换为看似成功的默认结果。</summary>
    private static void RequireGood(uint status)
    {
        if ((status & UaStatusCodeMasks.BadSeverity) != 0) throw new UaException(status, "The program control method failed.");
    }

    /// <summary>损坏成功包络使用协议解码错误，不能以空结果掩盖服务端合同缺失。</summary>
    private static UaException InvalidResponse() => new(UaStatusCodes.BadDecodingError, "The program call response has an invalid result envelope.");
}
