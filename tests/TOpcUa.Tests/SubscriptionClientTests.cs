using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>
/// 标准订阅客户端必须拒绝残缺成功响应、保留精确远端错误及取消，不能返回伪造的空目录。
/// </summary>
public sealed class SubscriptionClientTests
{
    /// <summary>
    /// 持久模式必须发送两个独立UInt32标量，响应逐输入结果和单标量输出遵循标准方法签名。
    /// </summary>
    [Test]
    public async Task DurableClientUsesTheExactTwoInputSignatureAndReturnsTheRevisedHours()
    {
        var calls = 0;
        var transport = new UaTypeDiscoveryTransport((request, _) =>
        {
            var method = ((CallRequest)request).MethodsToCall!.Single();
            Assert.That(method.ObjectId, Is.EqualTo(UaNodeIds.Server));
            Assert.That(method.MethodId, Is.EqualTo(UaNodeIds.ServerSetSubscriptionDurable));
            Assert.That(method.InputArguments!.Select(value => (value.Type, value.IsArray, value.GetUInt32())),
                Is.EqualTo(new[] { (UaBuiltInType.UInt32, false, uint.MaxValue), (UaBuiltInType.UInt32, false, 0u) }));
            calls++;
            return Task.FromResult<IUaServiceResponse>(new CallResponse
            {
                ResponseHeader = new ResponseHeader(),
                Results = new[]
            {
                new CallMethodResult { InputArgumentResults = new uint[2], InputArgumentDiagnosticInfos = new UaDiagnosticInfo[2],
                    OutputArguments = new[] { UaVariant.FromUInt32(24) } }
            }
            });
        });
        Assert.That(await new UaSubscriptionClient(transport).SetSubscriptionDurableAsync(uint.MaxValue), Is.EqualTo(24));
        Assert.That(calls, Is.EqualTo(1));
    }

    /// <summary>
    /// 坏标量、数组、缺失或多余输出以及错误逐输入长度都必须拒绝，不能默认为零小时或吞掉第二输入错误。
    /// </summary>
    [TestCase("zero", TestName = "DurableClientResponse_ZeroLifetime")]
    [TestCase("width", TestName = "DurableClientResponse_WrongWidth")]
    [TestCase("array", TestName = "DurableClientResponse_Array")]
    [TestCase("missing", TestName = "DurableClientResponse_MissingOutput")]
    [TestCase("extra", TestName = "DurableClientResponse_ExtraOutput")]
    [TestCase("inputs", TestName = "DurableClientResponse_InputCount")]
    [TestCase("diagnostics", TestName = "DurableClientResponse_DiagnosticCount")]
    [TestCase("status", TestName = "DurableClientResponse_SecondInputError")]
    public async Task DurableClientRejectsMalformedOrFailedMethodResponses(string fault)
    {
        var result = new CallMethodResult { OutputArguments = new[] { UaVariant.FromUInt32(24) } };
        if (fault == "zero") result.OutputArguments[0] = UaVariant.FromUInt32(0);
        if (fault == "width") result.OutputArguments[0] = UaVariant.FromInt32(24);
        if (fault == "array") result.OutputArguments[0] = new UaVariant(UaBuiltInType.UInt32, new uint[] { 24 }, true);
        if (fault == "missing") result.OutputArguments = null;
        if (fault == "extra") result.OutputArguments = new[] { UaVariant.FromUInt32(24), UaVariant.FromUInt32(24) };
        if (fault == "inputs") result.InputArgumentResults = new uint[1];
        if (fault == "diagnostics") result.InputArgumentDiagnosticInfos = new UaDiagnosticInfo[3];
        if (fault == "status") result.InputArgumentResults = new[] { UaStatusCodes.Good, UaStatusCodes.BadOutOfRange };
        var transport = new UaTypeDiscoveryTransport((_, _) => Task.FromResult<IUaServiceResponse>(new CallResponse
        { ResponseHeader = new ResponseHeader(), Results = new[] { result } }));
        var error = await Assert.ThrowsAsync<UaException>(async () => await new UaSubscriptionClient(transport).SetSubscriptionDurableAsync(17, 24));
        Assert.That(error!.StatusCode, Is.EqualTo(fault == "status" ? UaStatusCodes.BadOutOfRange : UaStatusCodes.BadDecodingError));
    }

    /// <summary>
    /// 空数组、显式一维尺寸及全宽重复句柄均保留原有配对，不额外排序或压缩。
    /// </summary>
    [TestCase(false, false, TestName = "SubscriptionClientHandles_FullWidthPairs")]
    [TestCase(false, true, TestName = "SubscriptionClientHandles_ExplicitSingleDimension")]
    [TestCase(true, false, TestName = "SubscriptionClientHandles_NullArraysAreEmpty")]
    public async Task ValidHandlePairsAndStandardMethodRequestsKeepTheirExactContract(bool empty, bool dimensions)
    {
        var calls = 0;
        var transport = new UaTypeDiscoveryTransport((request, _) =>
        {
            var call = ((CallRequest)request).MethodsToCall!;
            Assert.That(call, Has.Length.EqualTo(1));
            Assert.That(call[0].ObjectId, Is.EqualTo(UaNodeIds.Server));
            Assert.That(call[0].InputArguments, Has.Length.EqualTo(1));
            Assert.That(call[0].InputArguments![0].Type, Is.EqualTo(UaBuiltInType.UInt32));
            Assert.That(call[0].InputArguments![0].IsArray, Is.False);
            Assert.That(call[0].InputArguments![0].GetUInt32(), Is.EqualTo(uint.MaxValue));
            calls++;
            if (call[0].MethodId == UaNodeIds.ServerResendData)
                return Task.FromResult<IUaServiceResponse>(new CallResponse { ResponseHeader = new ResponseHeader(), Results = new[] { new CallMethodResult() } });
            Assert.That(call[0].MethodId, Is.EqualTo(UaNodeIds.ServerGetMonitoredItems));
            return Task.FromResult<IUaServiceResponse>(new CallResponse
            {
                ResponseHeader = new ResponseHeader(),
                Results = new[] { new CallMethodResult { OutputArguments = new[]
            {
                new UaVariant(UaBuiltInType.UInt32, empty ? null : new uint[] { uint.MaxValue, 7 }, true, dimensions ? new[] { 2 } : null),
                new UaVariant(UaBuiltInType.UInt32, empty ? null : new uint[] { 19, 19 }, true)
            } } }
            });
        });
        var methods = new UaSubscriptionClient(transport);
        var handles = await methods.GetMonitoredItemsAsync(uint.MaxValue);
        Assert.That(handles.ServerHandles.ToArray(), Is.EqualTo(empty ? Array.Empty<uint>() : new uint[] { uint.MaxValue, 7 }));
        Assert.That(handles.ClientHandles.ToArray(), Is.EqualTo(empty ? Array.Empty<uint>() : new uint[] { 19, 19 }));
        await methods.ResendDataAsync(uint.MaxValue);
        Assert.That(calls, Is.EqualTo(2));
    }

    /// <summary>
    /// 包络、元素类型、标量/矩阵及配对长度都必须有效，任一错误不能伪装成成功空目录。
    /// </summary>
    [TestCase("missing-results")]
    [TestCase("missing-header")]
    [TestCase("extra-results")]
    [TestCase("null-result")]
    [TestCase("missing-output")]
    [TestCase("extra-output")]
    [TestCase("scalar")]
    [TestCase("width")]
    [TestCase("storage")]
    [TestCase("matrix")]
    [TestCase("dimension-length")]
    [TestCase("mismatched-pairs")]
    [TestCase("input-count")]
    [TestCase("diagnostic-count")]
    [TestCase("resend-output")]
    public async Task MalformedSuccessfulResponsesFailDecoding(string fault)
    {
        var outputs = new[] { new UaVariant(UaBuiltInType.UInt32, new uint[] { 7 }, true), new UaVariant(UaBuiltInType.UInt32, new uint[] { 8 }, true) };
        if (fault == "scalar") outputs[0] = UaVariant.FromUInt32(7);
        if (fault == "width") outputs[0] = new UaVariant(UaBuiltInType.UInt64, new ulong[] { 7 }, true);
        if (fault == "storage") outputs[0] = new UaVariant(UaBuiltInType.UInt32, new ushort[] { 7 }, true);
        if (fault == "matrix") outputs[0] = new UaVariant(UaBuiltInType.UInt32, new uint[] { 7 }, true, new[] { 1, 1 });
        if (fault == "dimension-length") outputs[0] = new UaVariant(UaBuiltInType.UInt32, new uint[] { 7 }, true, new[] { 2 });
        if (fault == "mismatched-pairs") outputs[1] = new UaVariant(UaBuiltInType.UInt32, Array.Empty<uint>(), true);
        var result = new CallMethodResult { OutputArguments = outputs };
        if (fault == "missing-output") result.OutputArguments = null;
        if (fault == "extra-output") result.OutputArguments = new[] { outputs[0], outputs[1], outputs[1] };
        if (fault == "input-count") result.InputArgumentResults = new uint[2];
        if (fault == "diagnostic-count") result.InputArgumentDiagnosticInfos = new UaDiagnosticInfo[2];
        var calls = 0;
        var transport = new UaTypeDiscoveryTransport((_, _) =>
        {
            calls++;
            return Task.FromResult<IUaServiceResponse>(new CallResponse
            {
                ResponseHeader = fault == "missing-header" ? null! : new ResponseHeader(),
                Results = fault switch
                {
                    "missing-results" => null,
                    "extra-results" => new[] { result, result },
                    "null-result" => new[] { (CallMethodResult)null! },
                    _ => new[] { result }
                }
            });
        });
        var methods = new UaSubscriptionClient(transport);
        var error = await Assert.ThrowsAsync<UaException>(async () =>
        {
            if (fault == "resend-output") await methods.ResendDataAsync(7);
            else await methods.GetMonitoredItemsAsync(7);
        });
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(calls, Is.EqualTo(1));
    }

    /// <summary>
    /// 错误状态按服务、方法及逐输入位置保留，不能被后继输出校验替换成通用解码错误。
    /// </summary>
    [TestCase(0, UaStatusCodes.BadTimeout, TestName = "SubscriptionClientError_Service")]
    [TestCase(1, UaStatusCodes.BadSubscriptionIdInvalid, TestName = "SubscriptionClientError_Method")]
    [TestCase(2, UaStatusCodes.BadTypeMismatch, TestName = "SubscriptionClientError_Input")]
    public async Task ExactRemoteErrorsArePreserved(int position, uint expected)
    {
        var transport = new UaTypeDiscoveryTransport((_, _) => Task.FromResult<IUaServiceResponse>(new CallResponse
        {
            ResponseHeader = new ResponseHeader { ServiceResult = position == 0 ? expected : UaStatusCodes.Good },
            Results = new[] { new CallMethodResult
            {
                StatusCode = position == 1 ? expected : UaStatusCodes.Good,
                InputArgumentResults = position == 2 ? new[] { expected } : null,
                OutputArguments = new[] { new UaVariant(UaBuiltInType.UInt32, Array.Empty<uint>(), true), new UaVariant(UaBuiltInType.UInt32, Array.Empty<uint>(), true) }
            } }
        }));
        var error = await Assert.ThrowsAsync<UaException>(async () => await new UaSubscriptionClient(transport).GetMonitoredItemsAsync(7));
        Assert.That(error!.StatusCode, Is.EqualTo(expected));
    }

    /// <summary>
    /// 取消前不提交请求，等待期间取消不交付迟到输出；后继无取消操作仍使用同一传输成功完成。
    /// </summary>
    [TestCase(false, TestName = "SubscriptionClientCancellation_BeforeSend")]
    [TestCase(true, TestName = "SubscriptionClientCancellation_BeforeCompletion")]
    public async Task CancellationDoesNotReturnLateOutputAndTheTransportRemainsUsable(bool during)
    {
        using var cancellation = new CancellationTokenSource();
        var calls = 0;
        var transport = new UaTypeDiscoveryTransport((_, token) =>
        {
            calls++;
            if (token.CanBeCanceled) cancellation.Cancel();
            return Task.FromResult<IUaServiceResponse>(new CallResponse { ResponseHeader = new ResponseHeader(), Results = new[] { new CallMethodResult() } });
        });
        var methods = new UaSubscriptionClient(transport);
        if (!during) cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await methods.ResendDataAsync(7, cancellation.Token));
        Assert.That(calls, Is.EqualTo(during ? 1 : 0));
        await methods.ResendDataAsync(7);
        Assert.That(calls, Is.EqualTo(during ? 2 : 1));
    }
}
