using System;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 标准Server订阅方法客户端，借用现有逻辑会话及源生成Call服务，不接管连接或订阅生命周期。
/// </summary>
public sealed class UaSubscriptionClient
{
    /// <summary>
    /// 调用者拥有的已建会话传输，方法只提交普通标准Call请求。
    /// </summary>
    private readonly IUaServiceTransport _transport;

    /// <summary>
    /// 绑定传输而不创建会话，恢复后的原客户端或替代传输可以重新绑定同一订阅身份。
    /// </summary>
    public UaSubscriptionClient(IUaServiceTransport transport)
    {
        ArgumentNullException.ThrowIfNull(transport);
        _transport = transport;
    }

    /// <summary>
    /// 取得同一时刻的一一对应句柄，数组按服务器顺序返回，不按客户端句柄重新排序或去重。
    /// </summary>
    public async ValueTask<UaMonitoredItemHandles> GetMonitoredItemsAsync(uint subscriptionId, CancellationToken cancellationToken = default)
    {
        var result = await CallAsync(UaNodeIds.ServerGetMonitoredItems, subscriptionId, 2, cancellationToken).ConfigureAwait(false);
        var serverHandles = Handles(result.OutputArguments![0]);
        var clientHandles = Handles(result.OutputArguments[1]);
        if (serverHandles.Length != clientHandles.Length) throw InvalidResponse();
        return new UaMonitoredItemHandles(serverHandles, clientHandles);
    }

    /// <summary>
    /// 请求重发当前会话订阅的Reporting数据项，后续通知仍由正常Publish及确认流程消费。
    /// </summary>
    public async ValueTask ResendDataAsync(uint subscriptionId, CancellationToken cancellationToken = default)
        => _ = await CallAsync(UaNodeIds.ServerResendData, subscriptionId, 0, cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// 在创建监控项之前申请标准持久模式，返回服务器实际修订的小时数，不将错误或无效输出转换为默认寿命。
    /// </summary>
    public async ValueTask<uint> SetSubscriptionDurableAsync(uint subscriptionId, uint lifetimeInHours = 0,
        CancellationToken cancellationToken = default)
    {
        var result = await CallAsync(UaNodeIds.ServerSetSubscriptionDurable,
            new[] { UaVariant.FromUInt32(subscriptionId), UaVariant.FromUInt32(lifetimeInHours) }, 1, cancellationToken).ConfigureAwait(false);
        var value = result.OutputArguments![0];
        if (value.Type != UaBuiltInType.UInt32 || value.IsArray || value.Dimensions != null || value.Value is not uint hours || hours == 0)
            throw InvalidResponse();
        return hours;
    }

    /// <summary>
    /// 单参数标准方法只创建实际输入数组，不为共享验证再复制或包装一次。
    /// </summary>
    private ValueTask<CallMethodResult> CallAsync(UaNodeId method, uint subscription, int outputs, CancellationToken cancellationToken)
        => CallAsync(method, new[] { UaVariant.FromUInt32(subscription) }, outputs, cancellationToken);

    /// <summary>
    /// 验证服务及方法状态和完整参数包络，错误结果不能被空输出或默认值掩盖。
    /// </summary>
    private async ValueTask<CallMethodResult> CallAsync(UaNodeId method, UaVariant[] inputs, int outputs, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var response = await _transport.CallAsync(new CallRequest { MethodsToCall = new[]
        {
            new CallMethodRequest { ObjectId = UaNodeIds.Server, MethodId = method, InputArguments = inputs }
        } }, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (response.ResponseHeader == null) throw InvalidResponse();
        RequireGood(response.ResponseHeader.ServiceResult);
        if (response.Results is not { Length: 1 } || response.Results[0] is not { } result) throw InvalidResponse();
        RequireGood(result.StatusCode);
        if ((result.OutputArguments?.Length ?? 0) != outputs
            || result.InputArgumentResults is { Length: > 0 } statuses && statuses.Length != inputs.Length
            || result.InputArgumentDiagnosticInfos is { Length: > 0 } diagnostics && diagnostics.Length != inputs.Length)
            throw InvalidResponse();
        if (result.InputArgumentResults != null)
            foreach (var status in result.InputArgumentResults) RequireGood(status);
        return result;
    }

    /// <summary>
    /// UInt32一维数组接受标准空数组与显式一维尺寸，错误标签、标量及矩阵均明确拒绝。
    /// </summary>
    private static uint[] Handles(UaVariant variant)
    {
        if (variant.Type != UaBuiltInType.UInt32 || !variant.IsArray || variant.Value is not (null or uint[])) throw InvalidResponse();
        var handles = (uint[]?)variant.Value ?? Array.Empty<uint>();
        if (variant.Dimensions != null && (variant.Dimensions.Length != 1 || variant.Dimensions[0] != handles.Length)) throw InvalidResponse();
        return handles;
    }

    /// <summary>
    /// 精确保留远端服务或方法错误，便于调用者区分无此订阅与其它Session所有权拒绝。
    /// </summary>
    private static void RequireGood(uint status)
    {
        if ((status & UaStatusCodeMasks.BadSeverity) != 0)
            throw new UaException(status, "The standard subscription method failed.");
    }

    /// <summary>
    /// 无效成功响应不能转换成看似正常的空句柄目录。
    /// </summary>
    private static UaException InvalidResponse() => new(UaStatusCodes.BadDecodingError, "The subscription response does not match its standard signature.");
}

/// <summary>
/// GetMonitoredItems的独占解码结果，相同索引对应同一监控项，重复ClientHandle保持原样。
/// </summary>
public readonly record struct UaMonitoredItemHandles(ReadOnlyMemory<uint> ServerHandles, ReadOnlyMemory<uint> ClientHandles);
