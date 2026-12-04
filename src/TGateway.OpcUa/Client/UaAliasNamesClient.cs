using System;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 标准别名方法的源生成客户端；只借用已建立的会话，不接管连接或自动重放变更请求。
/// </summary>
public sealed partial class UaAliasNamesClient
{
    /// <summary>
    /// 使用现有静态生成的Call服务，不从方法名称反射查找调用入口。
    /// </summary>
    private readonly IUaServiceTransport _transport;

    /// <summary>
    /// 请求完成前调用方保持输入数组稳定，返回数组及结构归调用方独占。
    /// </summary>
    public UaAliasNamesClient(IUaServiceTransport transport)
    {
        ArgumentNullException.ThrowIfNull(transport);
        _transport = transport;
    }

    /// <summary>
    /// 精确核对单个方法结果，保留服务器方法级状态；缺失或额外的结果不能当作空数组成功。
    /// </summary>
    private async ValueTask<UaVariant> CallAsync(UaNodeId categoryId, UaNodeId methodId, UaVariant[] inputs, CancellationToken cancellationToken)
    {
        if (categoryId.IsNull) throw new ArgumentException("An alias category identifier is required.", nameof(categoryId));
        cancellationToken.ThrowIfCancellationRequested();
        var response = await _transport.CallAsync(new CallRequest { MethodsToCall = new[] { new CallMethodRequest {
            ObjectId = categoryId, MethodId = methodId, InputArguments = inputs } } }, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (response.ResponseHeader == null) throw InvalidResponse();
        RequireGood(response.ResponseHeader.ServiceResult);
        if (response.Results is not { Length: 1 } results || results[0] == null) throw InvalidResponse();
        var result = results[0];
        RequireGood(result.StatusCode);
        if (result.InputArgumentResults is { Length: > 0 } statuses && statuses.Length != inputs.Length
            || result.InputArgumentDiagnosticInfos is { Length: > 0 } diagnostics && diagnostics.Length != inputs.Length)
            throw InvalidResponse();
        if (result.InputArgumentResults != null) foreach (var status in result.InputArgumentResults) RequireGood(status);
        if (result.OutputArguments is not { Length: 1 } output) throw InvalidResponse();
        return output[0];
    }

    /// <summary>
    /// 状态数组必须保持UInt32线表示与一维形状，null数组按标准空结果表达。
    /// </summary>
    private static uint[] Statuses(UaVariant value)
    {
        if (value.Type != UaBuiltInType.StatusCode || !value.IsArray || value.Dimensions != null
            || value.Value is { } storage && storage.GetType() != typeof(uint[]))
            throw InvalidResponse();
        return (uint[]?)value.Value ?? Array.Empty<uint>();
    }

    /// <summary>
    /// 扩展对象必须逐个解码为声明结构，未知正文或错误编码身份不能混入成功结果。
    /// </summary>
    private static T[] Structures<T>(UaVariant value) where T : class, IUaEncodable
    {
        if (value.Type != UaBuiltInType.ExtensionObject || !value.IsArray || value.Dimensions != null
            || value.Value is not (null or UaExtensionObject[])) throw InvalidResponse();
        var source = (UaExtensionObject[]?)value.Value ?? Array.Empty<UaExtensionObject>();
        var result = new T[source.Length];
        for (var index = 0; index < result.Length; index++)
            result[index] = UaMessageEncoding.DecodeExtension(source[index]) as T ?? throw InvalidResponse();
        return result;
    }

    /// <summary>
    /// 对端响应合同错误独立于方法拒绝，不能回退到反射或宽松转换。
    /// </summary>
    private static UaException InvalidResponse() => new(UaStatusCodes.BadDecodingError, "The alias method response does not match its declared contract.");

    /// <summary>
    /// 服务、方法和逐参数拒绝保留原始状态码，不因外层包络成功丢失实际失败。
    /// </summary>
    private static void RequireGood(uint status)
    {
        if ((status & UaStatusCodeMasks.BadSeverity) != 0) throw new UaException(status, "The alias method failed.");
    }
}
