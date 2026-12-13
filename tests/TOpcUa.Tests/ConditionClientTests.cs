using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>生成的条件及指标方法必须在线上发送准确目标及参数，并拒绝残缺成功包络。</summary>
public sealed class ConditionClientTests
{
    /// <summary>显式区分条件根和搁置对象，目标混用必须在请求断言处暴露。</summary>
    private static readonly UaNodeId Condition = new("alarm", 1), Shelving = new("alarm/shelving", 1);

    /// <summary>逐项验证完整标准目录及参数值，不能让相似方法错误绑定同一个方法编号。</summary>
    [Test]
    public async Task AllStandardOperationsSendTheExactObjectMethodAndTypedArguments()
    {
        var eventId = new byte[] { 3, 1, 4 };
        var comment = new UaLocalizedText("操作说明", "zh-CN");
        var group = new UaNodeId("operators", 1);
        var expected = new Queue<(UaNodeId Object, UaNodeId Method, UaVariant[] Inputs)>();
        var calls = new List<Func<UaConditionClient, ValueTask>>();
        var ev = new UaVariant(UaBuiltInType.ByteString, eventId);
        var text = new UaVariant(UaBuiltInType.LocalizedText, comment);
        Add(expected, calls, Condition, UaNodeIds.ConditionTypeDisable, client => client.DisableAsync(Condition));
        Add(expected, calls, Condition, UaNodeIds.ConditionTypeEnable, client => client.EnableAsync(Condition));
        Add(expected, calls, Condition, UaNodeIds.ConditionTypeAddComment, client => client.AddCommentAsync(Condition, eventId, comment), ev, text);
        Add(expected, calls, UaNodeIds.ConditionType, UaNodeIds.ConditionTypeConditionRefresh, client => client.ConditionRefreshAsync(uint.MaxValue), UaVariant.FromUInt32(uint.MaxValue));
        Add(expected, calls, UaNodeIds.ConditionType, UaNodeIds.ConditionTypeConditionRefresh2, client => client.ConditionRefresh2Async(uint.MaxValue, 29), UaVariant.FromUInt32(uint.MaxValue), UaVariant.FromUInt32(29));
        Add(expected, calls, Condition, UaNodeIds.AcknowledgeableConditionTypeAcknowledge, client => client.AcknowledgeAsync(Condition, eventId, comment), ev, text);
        Add(expected, calls, Condition, UaNodeIds.AcknowledgeableConditionTypeConfirm, client => client.ConfirmAsync(Condition, eventId, comment), ev, text);
        Add(expected, calls, Condition, UaNodeIds.AlarmConditionTypeSilence, client => client.SilenceAsync(Condition));
        Add(expected, calls, Condition, UaNodeIds.AlarmConditionTypeSuppress, client => client.SuppressAsync(Condition));
        Add(expected, calls, Condition, UaNodeIds.AlarmConditionTypeSuppress2, client => client.Suppress2Async(Condition, comment), text);
        Add(expected, calls, Condition, UaNodeIds.AlarmConditionTypeUnsuppress, client => client.UnsuppressAsync(Condition));
        Add(expected, calls, Condition, UaNodeIds.AlarmConditionTypeUnsuppress2, client => client.Unsuppress2Async(Condition, comment), text);
        Add(expected, calls, Condition, UaNodeIds.AlarmConditionTypeRemoveFromService, client => client.RemoveFromServiceAsync(Condition));
        Add(expected, calls, Condition, UaNodeIds.AlarmConditionTypeRemoveFromService2, client => client.RemoveFromService2Async(Condition, comment), text);
        Add(expected, calls, Condition, UaNodeIds.AlarmConditionTypePlaceInService, client => client.PlaceInServiceAsync(Condition));
        Add(expected, calls, Condition, UaNodeIds.AlarmConditionTypePlaceInService2, client => client.PlaceInService2Async(Condition, comment), text);
        Add(expected, calls, Condition, UaNodeIds.AlarmConditionTypeReset, client => client.ResetAsync(Condition));
        Add(expected, calls, Condition, UaNodeIds.AlarmConditionTypeReset2, client => client.Reset2Async(Condition, comment), text);
        Add(expected, calls, Condition, UaNodeIds.AlarmMetricsTypeReset, client => client.ResetMetricsAsync(Condition));
        Add(expected, calls, Shelving, UaNodeIds.ShelvedStateMachineTypeTimedShelve, client => client.TimedShelveAsync(Shelving, 1234.5), UaVariant.FromDouble(1234.5));
        Add(expected, calls, Shelving, UaNodeIds.ShelvedStateMachineTypeTimedShelve2, client => client.TimedShelve2Async(Shelving, 5678.25, comment), UaVariant.FromDouble(5678.25), text);
        Add(expected, calls, Shelving, UaNodeIds.ShelvedStateMachineTypeUnshelve, client => client.UnshelveAsync(Shelving));
        Add(expected, calls, Shelving, UaNodeIds.ShelvedStateMachineTypeUnshelve2, client => client.Unshelve2Async(Shelving, comment), text);
        Add(expected, calls, Shelving, UaNodeIds.ShelvedStateMachineTypeOneShotShelve, client => client.OneShotShelveAsync(Shelving));
        Add(expected, calls, Shelving, UaNodeIds.ShelvedStateMachineTypeOneShotShelve2, client => client.OneShotShelve2Async(Shelving, comment), text);
        Add(expected, calls, Condition, UaNodeIds.DialogConditionTypeRespond, client => client.RespondAsync(Condition, int.MaxValue), UaVariant.FromInt32(int.MaxValue));
        Add(expected, calls, Condition, UaNodeIds.DialogConditionTypeRespond2, client => client.Respond2Async(Condition, -1, comment), UaVariant.FromInt32(-1), text);
        var observed = 0;
        var transport = new UaTypeDiscoveryTransport((request, _) =>
        {
            var method = ((CallRequest)request).MethodsToCall!.Single();
            if (method.MethodId == UaNodeIds.AlarmConditionTypeGetGroupMemberships)
            {
                Assert.That(method.ObjectId, Is.EqualTo(Condition));
                Assert.That(method.InputArguments, Is.Empty);
                observed++;
                return Reply(new CallMethodResult { OutputArguments = new[] { new UaVariant(UaBuiltInType.NodeId, new[] { group, group }, true, new[] { 2 }) } });
            }
            var next = expected.Dequeue();
            Assert.That(method.ObjectId, Is.EqualTo(next.Object));
            Assert.That(method.MethodId, Is.EqualTo(next.Method));
            Assert.That(method.InputArguments, Has.Length.EqualTo(next.Inputs.Length));
            for (var index = 0; index < next.Inputs.Length; index++)
            {
                Assert.That(method.InputArguments![index].Type, Is.EqualTo(next.Inputs[index].Type));
                Assert.That(method.InputArguments[index].IsArray, Is.False);
                Assert.That(method.InputArguments[index].Dimensions, Is.Null);
                Assert.That(method.InputArguments[index].Value, Is.EqualTo(next.Inputs[index].Value));
            }
            observed++;
            return Reply(new CallMethodResult());
        });
        var client = new UaConditionClient(transport);
        foreach (var call in calls) await call(client);
        Assert.That((await client.GetGroupMembershipsAsync(Condition)).ToArray(), Is.EqualTo(new[] { group, group }));
        Assert.That(expected, Is.Empty);
        Assert.That(observed, Is.EqualTo(28));
    }

    /// <summary>每个预期调用与实际执行委托一起登记，避免完整方法矩阵只验证编号而没有触发实际生成代码。</summary>
    private static void Add(Queue<(UaNodeId Object, UaNodeId Method, UaVariant[] Inputs)> expected,
        List<Func<UaConditionClient, ValueTask>> calls, UaNodeId target, UaNodeId method, Func<UaConditionClient, ValueTask> call, params UaVariant[] inputs)
    {
        expected.Enqueue((target, method, inputs));
        calls.Add(call);
    }

    /// <summary>失败状态与包络长度均逐层验证，成功方法不得吞掉第二输入错误或额外输出。</summary>
    [TestCase("header", TestName = "ConditionResponse_MissingHeader")]
    [TestCase("service", TestName = "ConditionResponse_ServiceFailure")]
    [TestCase("missing", TestName = "ConditionResponse_MissingResult")]
    [TestCase("null", TestName = "ConditionResponse_NullResult")]
    [TestCase("extra", TestName = "ConditionResponse_ExtraResult")]
    [TestCase("method", TestName = "ConditionResponse_MethodFailure")]
    [TestCase("inputs", TestName = "ConditionResponse_InputLength")]
    [TestCase("input-status", TestName = "ConditionResponse_SecondInputFailure")]
    [TestCase("diagnostics", TestName = "ConditionResponse_InputDiagnosticLength")]
    [TestCase("service-diagnostics", TestName = "ConditionResponse_ServiceDiagnosticLength")]
    [TestCase("outputs", TestName = "ConditionResponse_ExtraOutput")]
    public async Task MalformedOrFailedResponsesCannotReportACompletedOperation(string fault)
    {
        var result = new CallMethodResult();
        var response = new CallResponse { ResponseHeader = new ResponseHeader(), Results = new[] { result } };
        if (fault == "header") response.ResponseHeader = null!;
        if (fault == "service") response.ResponseHeader!.ServiceResult = UaStatusCodes.BadTimeout;
        if (fault == "missing") response.Results = null;
        if (fault == "null") response.Results = new CallMethodResult[] { null! };
        if (fault == "extra") response.Results = new[] { result, result };
        if (fault == "method") result.StatusCode = UaStatusCodes.BadInvalidState;
        if (fault == "inputs") result.InputArgumentResults = new uint[1];
        if (fault == "input-status") result.InputArgumentResults = new[] { UaStatusCodes.Good, UaStatusCodes.BadOutOfRange };
        if (fault == "diagnostics") result.InputArgumentDiagnosticInfos = new UaDiagnosticInfo[3];
        if (fault == "service-diagnostics") response.DiagnosticInfos = new UaDiagnosticInfo[2];
        if (fault == "outputs") result.OutputArguments = new[] { UaVariant.FromBoolean(true) };
        var transport = new UaTypeDiscoveryTransport((_, _) => Task.FromResult<IUaServiceResponse>(response));
        var error = await Assert.ThrowsAsync<UaException>(async () => await new UaConditionClient(transport).AddCommentAsync(Condition, new byte[] { 1 }, default));
        Assert.That(error!.StatusCode, Is.EqualTo(fault switch
        {
            "service" => UaStatusCodes.BadTimeout,
            "method" => UaStatusCodes.BadInvalidState,
            "input-status" => UaStatusCodes.BadOutOfRange,
            _ => UaStatusCodes.BadDecodingError
        }));
    }

    /// <summary>组输出必须是准确的节点一维数组，不能将错误成功响应转为空目录。</summary>
    [TestCase("scalar")]
    [TestCase("type")]
    [TestCase("storage")]
    [TestCase("matrix")]
    [TestCase("dimension")]
    [TestCase("missing")]
    public async Task InvalidGroupArraysAreRejected(string fault)
    {
        var value = new UaVariant(UaBuiltInType.NodeId, new[] { Condition }, true);
        if (fault == "scalar") value = new UaVariant(UaBuiltInType.NodeId, Condition);
        if (fault == "type") value = new UaVariant(UaBuiltInType.UInt32, new uint[] { 1 }, true);
        if (fault == "storage") value = new UaVariant(UaBuiltInType.NodeId, new[] { "alarm" }, true);
        if (fault == "matrix") value = value with { Dimensions = new[] { 1, 1 } };
        if (fault == "dimension") value = value with { Dimensions = new[] { 2 } };
        var transport = new UaTypeDiscoveryTransport((_, _) => Reply(new CallMethodResult { OutputArguments = fault == "missing" ? null : new[] { value } }));
        var error = await Assert.ThrowsAsync<UaException>(async () => await new UaConditionClient(transport).GetGroupMembershipsAsync(Condition));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
    }

    /// <summary>标准空数组两种编码均保持为空，不能强迫服务器发送不必要的非空数组正文。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task EmptyGroupArraysHaveTheStandardNullAndZeroLengthForms(bool nullArray)
    {
        var transport = new UaTypeDiscoveryTransport((_, _) => Reply(new CallMethodResult
        {
            OutputArguments = new[]
        {
            new UaVariant(UaBuiltInType.NodeId, nullArray ? null : Array.Empty<UaNodeId>(), true)
        }
        }));
        Assert.That((await new UaConditionClient(transport).GetGroupMembershipsAsync(Condition)).IsEmpty, Is.True);
    }

    /// <summary>预取消不提交请求，已提交后的取消也不能把迟到成功响应报告给调用者。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task CancellationBeforeOrAfterDispatchCannotBecomeSuccess(bool afterDispatch)
    {
        using var cancellation = new CancellationTokenSource();
        var calls = 0;
        var transport = new UaTypeDiscoveryTransport((_, _) =>
        {
            calls++;
            cancellation.Cancel();
            return Reply(new CallMethodResult());
        });
        if (!afterDispatch) cancellation.Cancel();
        await Assert.CatchAsync<OperationCanceledException>(async () => await new UaConditionClient(transport).EnableAsync(Condition, cancellation.Token));
        Assert.That(calls, Is.EqualTo(afterDispatch ? 1 : 0));
    }

    /// <summary>非空EventId的独占输入不能受宿主随后改写缓冲影响，空对象在提交之前明确拒绝。</summary>
    [Test]
    public async Task EventInputOwnsItsBytesAndNullObjectsNeverReachTheTransport()
    {
        var bytes = new byte[] { 1, 2, 3 };
        var entered = new TaskCompletionSource<CallRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new UaTypeDiscoveryTransport(async (request, _) =>
        {
            entered.SetResult((CallRequest)request);
            await released.Task;
            return new CallResponse { ResponseHeader = new ResponseHeader(), Results = new[] { new CallMethodResult() } };
        });
        var client = new UaConditionClient(transport);
        var pending = client.AddCommentAsync(Condition, bytes, default);
        var request = await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        bytes[0] = 9;
        Assert.That(request.MethodsToCall![0].InputArguments![0].Value, Is.EqualTo(new byte[] { 1, 2, 3 }));
        released.SetResult();
        await pending;
        await Assert.ThrowsAsync<ArgumentException>(async () => await client.EnableAsync(default));
    }

    /// <summary>响应始终包含真实服务头和单项方法结果，故障用例在对应层显式修改。</summary>
    private static Task<IUaServiceResponse> Reply(CallMethodResult result) => Task.FromResult<IUaServiceResponse>(
        new CallResponse { ResponseHeader = new ResponseHeader(), Results = new[] { result } });
}
