using System;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>程序客户端使用标准Call且保留派生签名，服务失败和损坏包络不得伪装成成功控制。</summary>
public sealed class ProgramClientTests
{
    /// <summary>全部生成入口共享同一个真实服务边界，逐一核对对象、方法、输入、输出及取消令牌。</summary>
    [Test]
    public async Task AllControlsPreserveTheDerivedSignatureAndBorrowedSession()
    {
        using var cancellation = new CancellationTokenSource();
        var id = new UaNodeId("client-program", 1);
        var methods = new[] { UaNodeIds.ProgramStateMachineTypeStart, UaNodeIds.ProgramStateMachineTypeSuspend,
            UaNodeIds.ProgramStateMachineTypeResume, UaNodeIds.ProgramStateMachineTypeHalt, UaNodeIds.ProgramStateMachineTypeReset };
        var inputs = new[] { UaVariant.FromUInt32(37) }; var count = 0;
        var output = new CallMethodResult { OutputArguments = new[] { UaVariant.FromUInt32(73) }, InputArgumentResults = new[] { UaStatusCodes.Good } };
        var transport = new UaTypeDiscoveryTransport((request, token) =>
        {
            Assert.That(token, Is.EqualTo(cancellation.Token));
            var calls = ((CallRequest)request).MethodsToCall!;
            Assert.That(calls, Has.Length.EqualTo(1));
            Assert.That(calls[0].ObjectId, Is.EqualTo(id));
            Assert.That(calls[0].MethodId, Is.EqualTo(methods[count++]));
            Assert.That(calls[0].InputArguments, Is.SameAs(inputs));
            return Task.FromResult<IUaServiceResponse>(new CallResponse { ResponseHeader = new(), Results = new[] { output } });
        });
        var client = new UaProgramClient(transport);
        var results = new[] { await client.StartAsync(id, inputs, cancellation.Token), await client.SuspendAsync(id, inputs, cancellation.Token),
            await client.ResumeAsync(id, inputs, cancellation.Token), await client.HaltAsync(id, inputs, cancellation.Token), await client.ResetAsync(id, inputs, cancellation.Token) };
        Assert.That(results, Is.All.SameAs(output));
        Assert.That(count, Is.EqualTo(methods.Length));
        Assert.That(results[0].OutputArguments![0].GetUInt32(), Is.EqualTo(73u));
    }

    /// <summary>服务、单项和逐参数拒绝原样传播标准码，不能只检查最外层成功。</summary>
    [TestCase("service", TestName = "ProgramClient_ServiceFailure")]
    [TestCase("method", TestName = "ProgramClient_MethodFailure")]
    [TestCase("argument", TestName = "ProgramClient_ArgumentFailure")]
    public async Task RejectedCallsPreserveTheOriginalProtocolStatus(string level)
    {
        var status = UaStatusCodes.BadTypeMismatch;
        var transport = new UaTypeDiscoveryTransport((_, _) => Task.FromResult<IUaServiceResponse>(new CallResponse
        {
            ResponseHeader = new() { ServiceResult = level == "service" ? status : UaStatusCodes.Good },
            Results = new[] { new CallMethodResult { StatusCode = level == "method" ? status : UaStatusCodes.Good,
                InputArgumentResults = new[] { level == "argument" ? status : UaStatusCodes.Good } } }
        }));
        var error = await Assert.ThrowsAsync<UaException>(async () => await new UaProgramClient(transport).StartAsync(new("client", 1), new[] { UaVariant.FromUInt32(1) }));
        Assert.That(error!.StatusCode, Is.EqualTo(status));
    }

    /// <summary>成功结果的数量和逐参数数组长度必须合法，缺失包络不能当作空输出。</summary>
    [TestCase("header", TestName = "ProgramClient_MissingHeader")]
    [TestCase("missing", TestName = "ProgramClient_MissingResults")]
    [TestCase("extra", TestName = "ProgramClient_ExtraResults")]
    [TestCase("null", TestName = "ProgramClient_NullResult")]
    [TestCase("arguments", TestName = "ProgramClient_ArgumentCount")]
    [TestCase("diagnostics", TestName = "ProgramClient_DiagnosticCount")]
    public async Task MalformedSuccessfulResponsesFailDecoding(string fault)
    {
        var result = new CallMethodResult
        {
            InputArgumentResults = fault == "arguments" ? new uint[2] : null,
            InputArgumentDiagnosticInfos = fault == "diagnostics" ? new[] { new UaDiagnosticInfo(), new UaDiagnosticInfo() } : null
        };
        var response = new CallResponse
        {
            ResponseHeader = fault == "header" ? null! : new(),
            Results = fault == "missing" ? null : fault == "extra" ? new[] { result, result } : fault == "null" ? new CallMethodResult[] { null! } : new[] { result }
        };
        var client = new UaProgramClient(new UaTypeDiscoveryTransport((_, _) => Task.FromResult<IUaServiceResponse>(response)));
        var error = await Assert.ThrowsAsync<UaException>(async () => await client.HaltAsync(new("client", 1), new[] { UaVariant.FromUInt32(1) }));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
    }

    /// <summary>取消在传输前后都复核，已取消请求不会发出，传输忽略取消也不能返回成功。</summary>
    [TestCase(false, TestName = "ProgramClient_CancelBeforeSend")]
    [TestCase(true, TestName = "ProgramClient_CancelAfterResponse")]
    public async Task CancellationCannotBecomeASuccessfulControl(bool afterResponse)
    {
        using var cancellation = new CancellationTokenSource(); var calls = 0;
        var client = new UaProgramClient(new UaTypeDiscoveryTransport((_, _) =>
        {
            calls++; cancellation.Cancel();
            return Task.FromResult<IUaServiceResponse>(new CallResponse { ResponseHeader = new(), Results = new[] { new CallMethodResult() } });
        }));
        if (!afterResponse) cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await client.ResetAsync(new("client", 1), cancellationToken: cancellation.Token));
        Assert.That(calls, Is.EqualTo(afterResponse ? 1 : 0));
    }
}
