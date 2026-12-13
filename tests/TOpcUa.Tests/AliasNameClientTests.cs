using System;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>
/// 高层别名客户端必须拒绝残缺或错形状成功结果，并保留服务、方法、参数失败和取消的实际语义。
/// </summary>
public sealed class AliasNameClientTests
{
    /// <summary>
    /// 具有识别性的分类和目标避免把方法身份混淆掩盖在空参数之下。
    /// </summary>
    private static readonly UaNodeId Category = new("alias-client", 1);

    /// <summary>
    /// 三层失败都保留原始状态码，参数失败不能被改写成没有诊断价值的解码错误。
    /// </summary>
    [TestCase("service")]
    [TestCase("method")]
    [TestCase("argument")]
    public async Task RejectionsPreserveTheExactProtocolStatus(string level)
    {
        var status = UaStatusCodes.BadTimeout;
        var response = new CallResponse
        {
            ResponseHeader = new() { ServiceResult = level == "service" ? status : UaStatusCodes.Good },
            Results = new[] { new CallMethodResult { StatusCode = level == "method" ? status : UaStatusCodes.Good,
                InputArgumentResults = new[] { level == "argument" ? status : UaStatusCodes.Good, UaStatusCodes.Good },
                OutputArguments = new[] { new UaVariant(UaBuiltInType.ExtensionObject, Array.Empty<UaExtensionObject>(), true) } } }
        };
        var error = await Assert.ThrowsAsync<UaException>(async () => await Client(response).FindAliasAsync(Category, "%", default));
        Assert.That(error!.StatusCode, Is.EqualTo(status));
    }

    /// <summary>
    /// 损坏包络、输出类型、秩和正文身份都必须拒绝，不能宽松转换成空或部分成功数组。
    /// </summary>
    [TestCase("header")]
    [TestCase("missing")]
    [TestCase("extra")]
    [TestCase("null")]
    [TestCase("arguments")]
    [TestCase("diagnostics")]
    [TestCase("outputs")]
    [TestCase("type")]
    [TestCase("scalar")]
    [TestCase("matrix")]
    [TestCase("storage")]
    [TestCase("body")]
    public async Task MalformedSuccessNeverBecomesAValidAliasResult(string fault)
    {
        var value = fault == "body" ? new[] { UaMessageEncoding.EncodeExtension(new Argument { Name = "wrong" }) } : Array.Empty<UaExtensionObject>();
        var output = new UaVariant(fault == "type" ? UaBuiltInType.String : UaBuiltInType.ExtensionObject,
            fault == "storage" ? Array.Empty<string>() : value, fault != "scalar", fault == "matrix" ? new[] { 0 } : null);
        var result = new CallMethodResult
        {
            InputArgumentResults = fault == "arguments" ? new uint[1] : null,
            InputArgumentDiagnosticInfos = fault == "diagnostics" ? new[] { new UaDiagnosticInfo() } : null,
            OutputArguments = fault == "outputs" ? Array.Empty<UaVariant>() : new[] { output }
        };
        var response = new CallResponse
        {
            ResponseHeader = fault == "header" ? null! : new(),
            Results = fault == "missing" ? null : fault == "extra" ? new[] { result, result } : fault == "null" ? new CallMethodResult[] { null! } : new[] { result }
        };
        var error = await Assert.ThrowsAsync<UaException>(async () => await Client(response).FindAliasAsync(Category, "%", default));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
    }

    /// <summary>
    /// 逐项状态必须保持UInt32且数量精确匹配请求，不能因Good外层包络接受短数组或额外状态。
    /// </summary>
    [TestCase(0, false)]
    [TestCase(2, false)]
    [TestCase(1, true)]
    public async Task MutationStatusShapeAndCountAreExact(int count, bool signed)
    {
        var response = new CallResponse
        {
            ResponseHeader = new(),
            Results = new[] { new CallMethodResult { OutputArguments = new[] {
            new UaVariant(UaBuiltInType.StatusCode, signed ? new int[count] : new uint[count], true) } } }
        };
        var error = await Assert.ThrowsAsync<UaException>(async () => await Client(response).DeleteAliasesFromCategoryAsync(Category, new[] { "a" }, new[] { new UaExpandedNodeId(Category) }));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
    }

    /// <summary>
    /// 取消在发送前和响应后分别复核，忽略令牌的传输不能把已取消查询报告为成功。
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task CancellationDoesNotSendOrAcceptALateResponse(bool late)
    {
        using var cancellation = new CancellationTokenSource(); var calls = 0;
        var client = new UaAliasNamesClient(new UaTypeDiscoveryTransport((_, _) =>
        {
            calls++; cancellation.Cancel();
            return Task.FromResult<IUaServiceResponse>(new CallResponse
            {
                ResponseHeader = new(),
                Results = new[] { new CallMethodResult {
                OutputArguments = new[] { new UaVariant(UaBuiltInType.ExtensionObject, Array.Empty<UaExtensionObject>(), true) } } }
            });
        }));
        if (!late) cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await client.FindAliasAsync(Category, "%", default, cancellation.Token));
        Assert.That(calls, Is.EqualTo(late ? 1 : 0));
    }

    /// <summary>
    /// 建立返回指定 Call 响应的别名客户端，供用例核对逐项结果和诊断。
    /// </summary>
    private static UaAliasNamesClient Client(CallResponse response)
        => new(new UaTypeDiscoveryTransport((_, _) => Task.FromResult<IUaServiceResponse>(response)));
}
