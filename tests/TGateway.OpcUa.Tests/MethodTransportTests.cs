using System;
using System.Buffers;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 经真实 Foundation TCP、Session 和生成服务验证方法元数据、逐项结果及取消后的连接可用性。
/// </summary>
public sealed class MethodTransportTests
{
    /// <summary>
    /// 各测试独立服务器中复用的方法业务身份。
    /// </summary>
    private static readonly UaNodeId MethodId = new("Double", 1);

    /// <summary>
    /// 输入参数属性与标准 Argument 类型身份分开。
    /// </summary>
    private static readonly UaNodeId InputId = new("Double.InputArguments", 1);

    /// <summary>
    /// 输出参数属性使用宿主定义的可读名称。
    /// </summary>
    private static readonly UaNodeId OutputId = new("Double.OutputArguments", 1);

    /// <summary>
    /// 不存在的对象用于验证混合批次中的对象查找失败。
    /// </summary>
    private static readonly UaNodeId UnknownObjectId = new("MissingObject", 1);

    /// <summary>
    /// 当前测试仅使用少量请求，最高句柄必定未登记为活动服务。
    /// </summary>
    private const uint UnknownRequestHandle = uint.MaxValue;

    /// <summary>
    /// 单 ByteString 输出的固定正文为类型编号 4、响应头 24、结果数 4、结果 21、诊断数 4 字节。
    /// </summary>
    private const int ByteStringResponseOverhead = 57;

    /// <summary>
    /// 显式句柄下首次活动取消为一，业务退场前重复取消及退场后取消均为零。
    /// </summary>
    [Test]
    public async Task CallCancelCountsOnlyTheFirstActiveCancellation()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var endpoint = CreateEndpoint();
        await using var server = new UaServer();
        Install(server, async (context, token) =>
        {
            if (context.InputArguments.Span[0].GetInt32() == 1)
            {
                using var registration = token.Register(() => cancelled.TrySetResult());
                entered.TrySetResult();
                await release.Task.WaitAsync(timeout.Token);
            }

            return new CallMethodResult { OutputArguments = new[] { UaVariant.FromInt32(42) } };
        });
        await server.StartAsync(endpoint, timeout.Token);
        using var peer = new UaTcpTestPeer();
        await peer.ConnectAsync(endpoint, timeout.Token);
        const uint activeHandle = 100;
        var callId = await peer.SendAsync(new CallRequest { MethodsToCall = new[] { Request(1) } }, activeHandle, timeout.Token);
        await entered.Task.WaitAsync(timeout.Token);
        try
        {
            var cancelId = await peer.SendAsync(new CancelRequest { RequestHandle = activeHandle }, 101, timeout.Token);
            var first = await peer.ReadResponseAsync(timeout.Token);
            Assert.That(first.RequestId, Is.EqualTo(cancelId));
            Assert.That(((CancelResponse)first.Response).CancelCount, Is.EqualTo(1));
            await cancelled.Task.WaitAsync(timeout.Token);
            var duplicateId = await peer.SendAsync(new CancelRequest { RequestHandle = activeHandle }, 102, timeout.Token);
            var duplicate = await peer.ReadResponseAsync(timeout.Token);
            Assert.That(duplicate.RequestId, Is.EqualTo(duplicateId));
            Assert.That(((CancelResponse)duplicate.Response).CancelCount, Is.Zero);
        }
        finally
        {
            release.TrySetResult();
        }

        var stopped = await peer.ReadResponseAsync(timeout.Token);
        Assert.That(stopped.RequestId, Is.EqualTo(callId));
        Assert.That(stopped.Response, Is.TypeOf<ServiceFault>());
        Assert.That(stopped.Response.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadRequestCancelledByClient));
        var completedId = await peer.SendAsync(new CancelRequest { RequestHandle = activeHandle }, 103, timeout.Token);
        var completed = await peer.ReadResponseAsync(timeout.Token);
        Assert.That(completed.RequestId, Is.EqualTo(completedId));
        Assert.That(((CancelResponse)completed.Response).CancelCount, Is.Zero);
        var nextId = await peer.SendAsync(new CallRequest { MethodsToCall = new[] { Request(2) } }, 104, timeout.Token);
        var next = await peer.ReadResponseAsync(timeout.Token);
        Assert.That(next.RequestId, Is.EqualTo(nextId));
        Assert.That(((CallResponse)next.Response).Results![0].OutputArguments![0].GetInt32(), Is.EqualTo(42));
        var normalCompletedId = await peer.SendAsync(new CancelRequest { RequestHandle = 104 }, 105, timeout.Token);
        var normalCompleted = await peer.ReadResponseAsync(timeout.Token);
        Assert.That(normalCompleted.RequestId, Is.EqualTo(normalCompletedId));
        Assert.That(((CancelResponse)normalCompleted.Response).CancelCount, Is.Zero);
    }

    /// <summary>
    /// 释放业务与提交 Cancel 同时发生时，两条响应各自关联正确，计数不重复且后继方法不受旧取消影响。
    /// </summary>
    [Test]
    public async Task CallCompletionRacingWithCancelKeepsLaterRequestsUsable()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var endpoint = CreateEndpoint();
        var calls = 0;
        await using var server = new UaServer();
        Install(server, async (context, token) =>
        {
            Interlocked.Increment(ref calls);
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            return new CallMethodResult { OutputArguments = new[] { UaVariant.FromInt32(context.InputArguments.Span[0].GetInt32()) } };
        });
        await server.StartAsync(endpoint, timeout.Token);
        using var peer = new UaTcpTestPeer();
        await peer.ConnectAsync(endpoint, timeout.Token);
        const int attempts = 16;
        for (var index = 0; index < attempts; index++)
        {
            entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var handle = (uint)(100 + index * 3);
            var callId = await peer.SendAsync(new CallRequest { MethodsToCall = new[] { Request(index) } }, handle, timeout.Token);
            await entered.Task.WaitAsync(timeout.Token);
            var cancelTask = peer.SendAsync(new CancelRequest { RequestHandle = handle }, handle + 1, timeout.Token);
            release.TrySetResult();
            var cancelId = await cancelTask;
            var first = await peer.ReadResponseAsync(timeout.Token);
            var second = await peer.ReadResponseAsync(timeout.Token);
            Assert.That(new[] { first.RequestId, second.RequestId }, Is.EquivalentTo(new[] { callId, cancelId }));
            var call = first.RequestId == callId ? first.Response : second.Response;
            var cancel = (CancelResponse)(first.RequestId == cancelId ? first.Response : second.Response);
            Assert.That(cancel.CancelCount, Is.LessThanOrEqualTo(1));
            if (call is CallResponse completed)
            {
                Assert.That(completed.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
                Assert.That(completed.Results[0].OutputArguments![0].GetInt32(), Is.EqualTo(index));
            }
            else
            {
                Assert.That(call, Is.TypeOf<ServiceFault>());
                Assert.That(call.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadRequestCancelledByClient));
                Assert.That(cancel.CancelCount, Is.EqualTo(1));
            }

            var duplicateId = await peer.SendAsync(new CancelRequest { RequestHandle = handle }, handle + 2, timeout.Token);
            var duplicate = await peer.ReadResponseAsync(timeout.Token);
            Assert.That(duplicate.RequestId, Is.EqualTo(duplicateId));
            Assert.That(((CancelResponse)duplicate.Response).CancelCount, Is.Zero);
        }

        var nextId = await peer.SendAsync(new CallRequest { MethodsToCall = new[] { Request(42) } }, 200, timeout.Token);
        var next = await peer.ReadResponseAsync(timeout.Token);
        Assert.That(next.RequestId, Is.EqualTo(nextId));
        Assert.That(((CallResponse)next.Response).Results![0].OutputArguments![0].GetInt32(), Is.EqualTo(42));
        Assert.That(calls, Is.EqualTo(attempts + 1));
    }

    /// <summary>
    /// 消息、块数和 Session 三类接收预算分别限制完整响应；最后合法字节成功，首个超限返回故障并恢复。
    /// </summary>
    [TestCase("message")]
    [TestCase("chunks")]
    [TestCase("session")]
    public async Task CallResponseQuotasIncludeTheWholeEnvelope(string quota)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var endpoint = CreateEndpoint();
        await using var server = new UaServer();
        Install(server, (context, _) => ValueTask.FromResult(new CallMethodResult
        {
            OutputArguments = new[] { new UaVariant(UaBuiltInType.ByteString, new byte[context.InputArguments.Span[0].GetInt32()]) }
        }));
        await server.StartAsync(endpoint, timeout.Token);
        using var peer = new UaTcpTestPeer();
        const uint maximumBody = UaTcpTestPeer.PayloadLength * 2;
        await peer.ConnectAsync(endpoint, timeout.Token, maximumMessage: quota == "message" ? maximumBody : 0,
            maximumChunks: quota == "chunks" ? 2u : 0, maximumResponse: quota == "session" ? maximumBody : 0);
        foreach (var delta in new[] { -1, 0, 1, -1 })
        {
            var expectedLength = (int)maximumBody + delta;
            var requestId = await peer.SendAsync(new CallRequest
            {
                MethodsToCall = new[] { Request(expectedLength - ByteStringResponseOverhead) }
            }, (uint)(100 + delta), timeout.Token);
            var response = await peer.ReadResponseAsync(timeout.Token);
            Assert.That(response.RequestId, Is.EqualTo(requestId));
            if (delta > 0)
            {
                Assert.That(response.Response, Is.TypeOf<ServiceFault>());
                Assert.That(response.Response.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadResponseTooLarge));
                Assert.That(response.Chunks, Is.EqualTo(1));
            }
            else
            {
                var result = ((CallResponse)response.Response).Results![0];
                Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.Good));
                Assert.That(((byte[])result.OutputArguments![0].Value!).Length, Is.EqualTo(expectedLength - ByteStringResponseOverhead));
                Assert.That(response.BodyLength, Is.EqualTo(expectedLength));
                Assert.That(response.Chunks, Is.EqualTo(2));
            }
        }
    }

    /// <summary>
    /// 多块大响应、超限故障和短响应交替后，已读大正文必须保持独占且故障不能携带成功前缀。
    /// </summary>
    [Test]
    public async Task MultiChunkResponsesRemainIndependentAcrossLaterResponsesAndFault()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var maximumLength = 2 * UaTcpTestPeer.PayloadLength + 127;
        var calls = 0;
        await using var server = new UaServer();
        Install(server, (context, _) =>
        {
            var length = context.InputArguments.Span[0].GetInt32();
            var value = new byte[length];
            Array.Fill(value, (byte)(length % 251));
            Interlocked.Increment(ref calls);
            return ValueTask.FromResult(new CallMethodResult { OutputArguments = new[] { new UaVariant(UaBuiltInType.ByteString, value) } });
        });
        var endpoint = CreateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        using var peer = new UaTcpTestPeer();
        await peer.ConnectAsync(endpoint, timeout.Token, maximumResponse: (uint)(maximumLength + ByteStringResponseOverhead));
        var firstId = await peer.SendAsync(new CallRequest { MethodsToCall = new[] { Request(maximumLength) } }, 101, timeout.Token);
        var first = await peer.ReadResponseAsync(timeout.Token);
        Assert.That(first.RequestId, Is.EqualTo(firstId));
        Assert.That(first.Response, Is.TypeOf<CallResponse>());
        var firstResult = ((CallResponse)first.Response).Results!.Single();
        Assert.That(firstResult.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var retained = (byte[])firstResult.OutputArguments!.Single().Value!;
        Assert.That(retained, Has.Length.EqualTo(maximumLength).And.All.EqualTo((byte)(maximumLength % 251)));
        Assert.That(first.Chunks, Is.EqualTo(3));
        var lengths = new[] { maximumLength + 1, 17, maximumLength - 1, 127 };
        for (var index = 0; index < lengths.Length; index++)
        {
            var length = lengths[index];
            var handle = (uint)(201 + index);
            var requestId = await peer.SendAsync(new CallRequest { MethodsToCall = new[] { Request(length) } }, handle, timeout.Token);
            var response = await peer.ReadResponseAsync(timeout.Token);
            Assert.That(response.RequestId, Is.EqualTo(requestId));
            Assert.That(response.Response.ResponseHeader.RequestHandle, Is.EqualTo(handle));
            if (length > maximumLength)
            {
                Assert.That(response.Response, Is.TypeOf<ServiceFault>());
                Assert.That(response.Response.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadResponseTooLarge));
                Assert.That(response.Chunks, Is.EqualTo(1));
            }
            else
            {
                Assert.That(response.Response, Is.TypeOf<CallResponse>());
                var result = ((CallResponse)response.Response).Results!.Single();
                Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.Good));
                var actual = result.OutputArguments!.Single();
                Assert.That(actual.Type, Is.EqualTo(UaBuiltInType.ByteString));
                Assert.That(actual.IsArray, Is.False);
                Assert.That((byte[])actual.Value!, Has.Length.EqualTo(length).And.All.EqualTo((byte)(length % 251)));
                Assert.That(response.BodyLength, Is.EqualTo(length + ByteStringResponseOverhead));
            }
            Assert.That(retained, Has.Length.EqualTo(maximumLength).And.All.EqualTo((byte)(maximumLength % 251)));
        }
        Assert.That(calls, Is.EqualTo(lengths.Length + 1));
        Assert.That(timeout.IsCancellationRequested, Is.False);
    }

    /// <summary>
    /// 中止未完成的 Call 分块不会调用业务，也不会污染同连接后继完整请求。
    /// </summary>
    [Test]
    public async Task AbortedCallChunksNeverReachTheHandler()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var endpoint = CreateEndpoint();
        var calls = 0;
        await using var server = new UaServer();
        Install(server, (_, _) =>
        {
            calls++;
            return ValueTask.FromResult(new CallMethodResult { OutputArguments = new[] { UaVariant.FromInt32(42) } });
        });
        await server.StartAsync(endpoint, timeout.Token);
        using var peer = new UaTcpTestPeer();
        await peer.ConnectAsync(endpoint, timeout.Token);
        var abortedId = await peer.SendAsync(new CallRequest { MethodsToCall = new[] { Request(1) } }, 100, timeout.Token, (byte)'C');
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        writer.WriteUInt32(UaStatusCodes.BadRequestCancelledByClient);
        writer.WriteString("Test request aborted.");
        await peer.SendChunkAsync(UaTcpMessageType.Message, (byte)'A', abortedId, buffer.WrittenMemory, timeout.Token);
        var nextId = await peer.SendAsync(new CallRequest { MethodsToCall = new[] { Request(2) } }, 101, timeout.Token);
        var response = await peer.ReadResponseAsync(timeout.Token);
        Assert.That(response.RequestId, Is.EqualTo(nextId));
        Assert.That(((CallResponse)response.Response).Results![0].OutputArguments![0].GetInt32(), Is.EqualTo(42));
        Assert.That(calls, Is.EqualTo(1));
    }

    /// <summary>
    /// 业务结果中的非法 UTF-16 不得使整批响应或连接失效，嵌套字段同样检查。
    /// </summary>
    [Test]
    public async Task CallMalformedTextRemainsPerOperation(
        [Values(UaBuiltInType.String, UaBuiltInType.XmlElement, UaBuiltInType.NodeId, UaBuiltInType.ExpandedNodeId,
            UaBuiltInType.QualifiedName, UaBuiltInType.LocalizedText, UaBuiltInType.ExtensionObject,
            UaBuiltInType.DiagnosticInfo, UaBuiltInType.DataValue, UaBuiltInType.Variant)] UaBuiltInType type,
        [Values(false, true)] bool asArray)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var invalidText = "invalid\ud800";
        var output = type switch
        {
            UaBuiltInType.String or UaBuiltInType.XmlElement => new UaVariant(type, invalidText),
            UaBuiltInType.NodeId => new UaVariant(type, new UaNodeId(invalidText, 1)),
            UaBuiltInType.ExpandedNodeId => new UaVariant(type, new UaExpandedNodeId(UaNodeIds.ObjectsFolder, invalidText)),
            UaBuiltInType.QualifiedName => new UaVariant(type, new UaQualifiedName(1, invalidText)),
            UaBuiltInType.LocalizedText => new UaVariant(type, new UaLocalizedText("valid", invalidText)),
            UaBuiltInType.ExtensionObject => new UaVariant(type, new UaExtensionObject(new UaNodeId(invalidText, 1), 1, Array.Empty<byte>())),
            UaBuiltInType.DiagnosticInfo => new UaVariant(type, new UaDiagnosticInfo { AdditionalInfo = invalidText }),
            UaBuiltInType.DataValue => new UaVariant(type, new UaDataValue(new UaVariant(UaBuiltInType.String, invalidText))),
            _ => new UaVariant(type, new[] { new UaVariant(UaBuiltInType.String, invalidText) }, true)
        };
        if (asArray)
        {
            output = type switch
            {
                UaBuiltInType.String or UaBuiltInType.XmlElement => new UaVariant(type, new[] { (string)output.Value! }, true),
                UaBuiltInType.NodeId => new UaVariant(type, new[] { (UaNodeId)output.Value! }, true),
                UaBuiltInType.ExpandedNodeId => new UaVariant(type, new[] { (UaExpandedNodeId)output.Value! }, true),
                UaBuiltInType.QualifiedName => new UaVariant(type, new[] { (UaQualifiedName)output.Value! }, true),
                UaBuiltInType.LocalizedText => new UaVariant(type, new[] { (UaLocalizedText)output.Value! }, true),
                UaBuiltInType.ExtensionObject => new UaVariant(type, new[] { (UaExtensionObject)output.Value! }, true),
                UaBuiltInType.DiagnosticInfo => new UaVariant(type, new[] { (UaDiagnosticInfo)output.Value! }, true),
                UaBuiltInType.DataValue => new UaVariant(type, new[] { (UaDataValue)output.Value! }, true),
                _ => new UaVariant(type, new[] { output }, true)
            };
        }
        var endpoint = CreateEndpoint();
        await using var server = new UaServer();
        Install(server, (context, _) => ValueTask.FromResult(new CallMethodResult
        {
            OutputArguments = new[] { (int)context.InputArguments.Span[0].Value! < 0
                ? output : UaVariant.FromInt32((int)context.InputArguments.Span[0].Value! * 2) }
        }), UaValueRanks.Any);
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var response = await client.CallAsync(new CallRequest
        {
            MethodsToCall = new[] { Request(2), Request(-1), Request(3) }
        }, timeout.Token);
        Assert.That(response.Results!.Select(item => item.StatusCode), Is.EqualTo(new[]
        {
            UaStatusCodes.Good, UaStatusCodes.BadUnexpectedError, UaStatusCodes.Good
        }));
        Assert.That(response.Results![0].OutputArguments![0].GetInt32(), Is.EqualTo(4));
        Assert.That(response.Results[1].OutputArguments, Is.Null.Or.Empty);
        Assert.That(response.Results[2].OutputArguments![0].GetInt32(), Is.EqualTo(6));
        var recovered = await client.CallAsync(new CallRequest { MethodsToCall = new[] { Request(5) } }, timeout.Token);
        Assert.That(recovered.Results![0].OutputArguments![0].GetInt32(), Is.EqualTo(10));
    }

    /// <summary>
    /// 字段和数组的最后合法长度可返回，首个超限结果被隔离且后继服务仍可使用连接。
    /// </summary>
    [TestCase(UaBuiltInType.ByteString)]
    [TestCase(UaBuiltInType.Byte)]
    [TestCase(UaBuiltInType.String)]
    public async Task CallFieldQuotasPreserveTheBoundaryAndOtherResults(UaBuiltInType type)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var maximum = type == UaBuiltInType.Byte ? UaEncodingLimits.Default.MaxArrayLength : UaEncodingLimits.Default.MaxByteStringLength;
        var endpoint = CreateEndpoint();
        await using var server = new UaServer();
        Install(server, (context, _) =>
        {
            var offset = context.InputArguments.Span[0].GetInt32();
            var length = offset == int.MinValue ? 0 : maximum + offset;
            var output = offset == int.MinValue ? UaVariant.FromInt32(42)
                : type == UaBuiltInType.String ? new UaVariant(type, new string('x', length))
                : new UaVariant(type, new byte[length], type == UaBuiltInType.Byte);
            return ValueTask.FromResult(new CallMethodResult { OutputArguments = new[] { output } });
        }, UaValueRanks.Any);
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        foreach (var offset in new[] { -1, 0 })
        {
            var response = await client.CallAsync(new CallRequest
            {
                MethodsToCall = new[] { Request(offset), Request(1), Request(int.MinValue) }
            }, timeout.Token);
            Assert.That(response.Results!.Select(item => item.StatusCode), Is.EqualTo(new[]
            {
                UaStatusCodes.Good, UaStatusCodes.BadUnexpectedError, UaStatusCodes.Good
            }));
            Assert.That(response.Results![1].OutputArguments, Is.Null.Or.Empty);
            Assert.That(response.Results[2].OutputArguments![0].GetInt32(), Is.EqualTo(42));
            var output = response.Results[0].OutputArguments![0];
            Assert.That(output.Type, Is.EqualTo(type));
            Assert.That(output.IsArray, Is.EqualTo(type == UaBuiltInType.Byte));
            var length = type == UaBuiltInType.String ? ((string)output.Value!).Length : ((byte[])output.Value!).Length;
            Assert.That(length, Is.EqualTo(maximum + offset));
            Assert.That(type == UaBuiltInType.String ? ((string)output.Value!).All(character => character == 'x')
                : ((byte[])output.Value!).All(value => value == 0), Is.True);
        }

        var recovered = await client.CancelAsync(new CancelRequest { RequestHandle = UnknownRequestHandle }, timeout.Token);
        Assert.That(recovered.CancelCount, Is.Zero);
    }

    /// <summary>
    /// 多项合法字段的总和超过本地正文预算时返回服务故障，已执行操作不伪装回滚且连接可恢复。
    /// </summary>
    [Test]
    public async Task CallOversizedAggregateReturnsARecoverableServiceFault()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var endpoint = CreateEndpoint();
        var payload = new byte[UaEncodingLimits.Default.MaxByteStringLength];
        var calls = 0;
        await using var server = new UaServer();
        Install(server, (context, _) =>
        {
            calls++;
            return ValueTask.FromResult(new CallMethodResult
            {
                OutputArguments = new[] { context.InputArguments.Span[0].GetInt32() == 0 ? UaVariant.FromInt32(42)
                    : new UaVariant(UaBuiltInType.ByteString, payload) }
            });
        });
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var error = await Assert.ThrowsAsync<UaException>(async () => await client.CallAsync(new CallRequest
        {
            MethodsToCall = new[] { Request(1), Request(1), Request(1), Request(1) }
        }, timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadResponseTooLarge));
        Assert.That(calls, Is.EqualTo(4));
        var recovered = await client.CallAsync(new CallRequest { MethodsToCall = new[] { Request(0) } }, timeout.Token);
        Assert.That(recovered.Results![0].OutputArguments![0].GetInt32(), Is.EqualTo(42));
        Assert.That(calls, Is.EqualTo(5));
    }

    /// <summary>
    /// 逐输入诊断的非法文本同样只拒绝所属方法，业务失败结果不能借诊断破坏响应。
    /// </summary>
    [TestCase(UaStatusCodes.Good)]
    [TestCase(UaStatusCodes.BadInvalidArgument)]
    public async Task CallInputDiagnosticsRejectMalformedTextPerOperation(uint status)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var endpoint = CreateEndpoint();
        await using var server = new UaServer();
        Install(server, (context, _) => ValueTask.FromResult(context.InputArguments.Span[0].GetInt32() < 0
            ? new CallMethodResult
            {
                StatusCode = status,
                InputArgumentDiagnosticInfos = new[] { new UaDiagnosticInfo { AdditionalInfo = "invalid\udfff" } },
                OutputArguments = new[] { UaVariant.FromInt32(42) }
            }
            : new CallMethodResult { OutputArguments = new[] { UaVariant.FromInt32(42) } }));
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var response = await client.CallAsync(new CallRequest { MethodsToCall = new[] { Request(1), Request(-1), Request(2) } }, timeout.Token);
        Assert.That(response.Results!.Select(result => result.StatusCode), Is.EqualTo(new[]
        {
            UaStatusCodes.Good, UaStatusCodes.BadUnexpectedError, UaStatusCodes.Good
        }));
        Assert.That(response.Results![1].InputArgumentDiagnosticInfos, Is.Null.Or.Empty);
        Assert.That(response.Results[1].OutputArguments, Is.Null.Or.Empty);
        Assert.That(response.Results[0].OutputArguments![0].GetInt32(), Is.EqualTo(42));
        Assert.That(response.Results[2].OutputArguments![0].GetInt32(), Is.EqualTo(42));
    }

    /// <summary>
    /// 参数可经浏览和读取发现；类型错误、未知对象、应用拒绝和不可编码输出均只影响对应项。
    /// </summary>
    [Test]
    public async Task CallServicesPreserveMetadataAndPartialResults()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var endpoint = CreateEndpoint();
        var calls = 0;
        await using var server = new UaServer();
        Install(server, (context, _) =>
        {
            calls++;
            var value = (int)context.InputArguments.Span[0].Value!;
            if (value == -1)
            {
                throw new UaException(UaStatusCodes.BadNotSupported, "Application rejected this input.");
            }

            var output = value switch
            {
                -2 => new UaVariant(UaBuiltInType.DataValue, new UaDataValue(new UaVariant(UaBuiltInType.Int32, 1L))),
                -3 => new UaVariant(UaBuiltInType.Int32, 1L),
                _ => new UaVariant(UaBuiltInType.Int32, checked(value * 2))
            };
            return ValueTask.FromResult(new CallMethodResult
            {
                OutputArguments = new[] { output }
            });
        });
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var browsed = await client.BrowseAsync(new BrowseRequest
        {
            NodesToBrowse = new[]
            {
                new BrowseDescription
                {
                    NodeId = MethodId,
                    ReferenceTypeId = UaNodeIds.HasProperty,
                    BrowseDirection = BrowseDirection.Forward,
                    ResultMask = UaBrowseResultMasks.All
                }
            }
        }, timeout.Token);
        Assert.That(browsed.Results, Has.Length.EqualTo(1));
        Assert.That(browsed.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var properties = browsed.Results[0].References!;
        Assert.That(properties.Select(value => value.BrowseName.Name), Is.EqualTo(new[] { "InputArguments", "OutputArguments" }));
        Assert.That(properties.Select(value => value.NodeId.NodeId), Is.EqualTo(new[] { InputId, OutputId }));
        var metadata = await client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = properties.Select(value => new ReadValueId
            {
                NodeId = value.NodeId.NodeId,
                AttributeId = UaAttributeIds.Value
            }).ToArray()
        }, timeout.Token);
        Assert.That(metadata.Results, Has.Length.EqualTo(2));
        Assert.That(metadata.Results!.Select(value => value.StatusCode), Is.All.EqualTo(UaStatusCodes.Good));
        var input = (Argument)UaMessageEncoding.DecodeExtension(((UaExtensionObject[])metadata.Results![0].Value!.Value.Value!)[0])!;
        var output = (Argument)UaMessageEncoding.DecodeExtension(((UaExtensionObject[])metadata.Results![1].Value!.Value.Value!)[0])!;
        Assert.That(input.Name, Is.EqualTo("Value"));
        Assert.That(input.DataType, Is.EqualTo(UaNodeIds.Int32));
        Assert.That(input.ValueRank, Is.EqualTo(UaValueRanks.Scalar));
        Assert.That(output.Name, Is.EqualTo("Result"));
        Assert.That(output.DataType, Is.EqualTo(UaNodeIds.BaseDataType));
        var unknown = Request(1);
        unknown.ObjectId = UnknownObjectId;
        var invalid = Request(1);
        invalid.InputArguments = new[] { new UaVariant(UaBuiltInType.String, "invalid") };
        var response = await client.CallAsync(new CallRequest
        {
            MethodsToCall = new[] { Request(2), invalid, unknown, Request(-1), Request(-2), Request(-3), Request(5) }
        }, timeout.Token);
        Assert.That(response.Results!.Select(value => value.StatusCode), Is.EqualTo(new[]
        {
            UaStatusCodes.Good,
            UaStatusCodes.BadInvalidArgument,
            UaStatusCodes.BadNodeIdUnknown,
            UaStatusCodes.BadNotSupported,
            UaStatusCodes.BadUnexpectedError,
            UaStatusCodes.BadUnexpectedError,
            UaStatusCodes.Good
        }));
        Assert.That(response.Results![0].OutputArguments![0].Value, Is.EqualTo(4));
        Assert.That(response.Results[1].InputArgumentResults, Is.EqualTo(new[] { UaStatusCodes.BadTypeMismatch }));
        Assert.That(response.Results[4].OutputArguments, Is.Null.Or.Empty);
        Assert.That(response.Results[6].OutputArguments![0].Value, Is.EqualTo(10));
        Assert.That(calls, Is.EqualTo(5));
        var error = await Assert.ThrowsAsync<UaException>(async () => await client.CallAsync(new CallRequest(), timeout.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadNothingToDo));
        var recovered = await client.CallAsync(new CallRequest
        {
            MethodsToCall = new[] { Request(7) }
        }, timeout.Token);
        Assert.That(recovered.Results![0].OutputArguments![0].Value, Is.EqualTo(14));
    }

    /// <summary>
    /// 挂起方法不阻塞同连接服务；本地取消发送标准 Cancel，异常取消回调与迟到响应不污染后继调用。
    /// </summary>
    [Test]
    public async Task CallCancellationDoesNotBlockOtherRequests()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellationObserved = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var endpoint = CreateEndpoint();
        await using var server = new UaServer();
        Install(server, async (context, token) =>
        {
            var value = (int)context.InputArguments.Span[0].Value!;
            if (value == 1)
            {
                using var registration = token.Register(static () => throw new InvalidOperationException("Application cancellation callback failed."));
                entered.TrySetResult();
                try
                {
                    await release.Task.WaitAsync(token);
                }
                finally
                {
                    cancellationObserved.TrySetResult(token.IsCancellationRequested);
                }
            }

            return new CallMethodResult
            {
                OutputArguments = new[] { new UaVariant(UaBuiltInType.Int32, value * 2) }
            };
        });
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient
        {
            OperationTimeout = (int)TimeSpan.FromMinutes(1).TotalMilliseconds
        };
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var request = new CallRequest
        {
            RequestHeader = new RequestHeader
            {
                RequestHandle = UnknownRequestHandle
            },
            MethodsToCall = new[] { Request(1) }
        };
        var pending = client.CallAsync(request, cancelled.Token).AsTask();
        await entered.Task.WaitAsync(timeout.Token);
        var independent = await client.CallAsync(new CallRequest
        {
            MethodsToCall = new[] { Request(6) }
        }, timeout.Token);
        Assert.That(independent.Results![0].OutputArguments![0].Value, Is.EqualTo(12));
        Assert.That(pending.IsCompleted, Is.False);
        cancelled.Cancel();
        await Assert.CatchAsync<OperationCanceledException>(async () => await pending);
        Assert.That(await cancellationObserved.Task.WaitAsync(timeout.Token), Is.True);
        Assert.That(request.RequestHeader.RequestHandle, Is.EqualTo(UnknownRequestHandle));
        var next = await Task.WhenAll(Enumerable.Range(2, 32).Select(async value =>
        {
            var result = await client.CallAsync(new CallRequest
            {
                MethodsToCall = new[] { Request(value) }
            }, timeout.Token);
            Assert.That(result.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
            return (int)result.Results[0].OutputArguments![0].Value!;
        }));
        Assert.That(next, Is.EqualTo(Enumerable.Range(2, 32).Select(value => value * 2)));
        var noActive = await client.CancelAsync(new CancelRequest
        {
            RequestHandle = UnknownRequestHandle
        }, timeout.Token);
        Assert.That(noActive.CancelCount, Is.Zero);
    }

    /// <summary>
    /// 方法诊断须预留响应和结果结构的深度，临界合法值成功，超限值只拒绝本操作。
    /// </summary>
    [Test]
    public async Task CallDiagnosticsHonorTheWholeResponseDepthBudget()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var endpoint = CreateEndpoint();
        await using var server = new UaServer();
        Install(server, (context, _) =>
        {
            var count = UaEncodingLimits.Default.MaxDepth - (int)context.InputArguments.Span[0].Value!;
            var diagnostic = new UaDiagnosticInfo
            {
                AdditionalInfo = "Boundary diagnostic."
            };
            for (var index = 1; index < count; index++)
            {
                diagnostic = new UaDiagnosticInfo
                {
                    InnerDiagnosticInfo = diagnostic
                };
            }

            return ValueTask.FromResult(new CallMethodResult
            {
                OutputArguments = new[] { new UaVariant(UaBuiltInType.Int32, count) },
                InputArgumentDiagnosticInfos = new[] { diagnostic }
            });
        });
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var response = await client.CallAsync(new CallRequest
        {
            MethodsToCall = new[] { Request(2), Request(1), Request(2) }
        }, timeout.Token);
        Assert.That(response.Results!.Select(item => item.StatusCode), Is.EqualTo(new[]
        {
            UaStatusCodes.Good,
            UaStatusCodes.BadUnexpectedError,
            UaStatusCodes.Good
        }));
        Assert.That(response.Results![1].InputArgumentDiagnosticInfos, Is.Null.Or.Empty);
        Assert.That(response.Results[1].OutputArguments, Is.Null.Or.Empty);
        foreach (var result in new[] { response.Results[0], response.Results[2] })
        {
            var diagnostic = result.InputArgumentDiagnosticInfos![0];
            var count = 0;
            while (diagnostic != null)
            {
                count++;
                if (diagnostic.InnerDiagnosticInfo == null)
                {
                    Assert.That(diagnostic.AdditionalInfo, Is.EqualTo("Boundary diagnostic."));
                }

                diagnostic = diagnostic.InnerDiagnosticInfo;
            }

            Assert.That(count, Is.EqualTo(UaEncodingLimits.Default.MaxDepth - 2));
            Assert.That(result.OutputArguments![0].Value, Is.EqualTo(count));
        }
    }

    /// <summary>
    /// 合法嵌套数组采用实际 codec 预算，超过旧局部阈值仍完整返回，首个超限值只拒绝本项。
    /// </summary>
    [Test]
    public async Task CallVariantsUseTheWholeEncodingDepthBudget()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var endpoint = CreateEndpoint();
        await using var server = new UaServer();
        Install(server, (context, _) =>
        {
            var depth = (int)context.InputArguments.Span[0].Value!;
            var output = new UaVariant(UaBuiltInType.Int32, 42);
            for (var index = 1; index < depth; index++)
            {
                output = new UaVariant(UaBuiltInType.Variant, new[] { output }, true);
            }

            return ValueTask.FromResult(new CallMethodResult
            {
                OutputArguments = new[] { output }
            });
        }, UaValueRanks.Any);
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var validDepth = UaEncodingLimits.Default.MaxDepth - 2;
        var response = await client.CallAsync(new CallRequest
        {
            MethodsToCall = new[] { Request(65), Request(validDepth), Request(validDepth + 1), Request(1) }
        }, timeout.Token);
        Assert.That(response.Results!.Select(item => item.StatusCode), Is.EqualTo(new[]
        {
            UaStatusCodes.Good,
            UaStatusCodes.Good,
            UaStatusCodes.BadUnexpectedError,
            UaStatusCodes.Good
        }));
        Assert.That(response.Results![2].OutputArguments, Is.Null.Or.Empty);
        foreach (var index in new[] { 0, 1, 3 })
        {
            var value = response.Results[index].OutputArguments![0];
            var depth = 1;
            while (value.Type == UaBuiltInType.Variant)
            {
                Assert.That(value.IsArray, Is.True);
                var elements = (UaVariant[])value.Value!;
                Assert.That(elements, Has.Length.EqualTo(1));
                value = elements[0];
                depth++;
            }

            Assert.That(value.Type, Is.EqualTo(UaBuiltInType.Int32));
            Assert.That(value.Value, Is.EqualTo(42));
            Assert.That(depth, Is.EqualTo(index == 0 ? 65 : index == 1 ? validDepth : 1));
        }
    }

    /// <summary>
    /// 服务器释放取消已进入业务的挂起方法，并等其退场；客户端不会永久保留等待项。
    /// </summary>
    [Test]
    public async Task ServerShutdownCancelsAnAwaitingMethod()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var endpoint = CreateEndpoint();
        await using var server = new UaServer();
        Install(server, async (_, token) =>
        {
            entered.TrySetResult();
            try
            {
                await release.Task.WaitAsync(token);
            }
            finally
            {
                exited.TrySetResult(token.IsCancellationRequested);
            }

            return new CallMethodResult();
        });
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var pending = client.CallAsync(new CallRequest
        {
            MethodsToCall = new[] { Request(1) }
        }, timeout.Token).AsTask();
        await entered.Task.WaitAsync(timeout.Token);
        await server.DisposeAsync().AsTask().WaitAsync(timeout.Token);
        Assert.That(await exited.Task.WaitAsync(timeout.Token), Is.True);
        var stopped = await Assert.ThrowsAsync<UaException>(async () => await pending.WaitAsync(timeout.Token));
        Assert.That(stopped!.StatusCode, Is.AnyOf(UaStatusCodes.BadSecureChannelClosed, UaStatusCodes.BadRequestCancelledByClient));
        Assert.That(timeout.IsCancellationRequested, Is.False);
    }

    /// <summary>
    /// 独立测试端点使用系统分配的临时端口，监听由被测 Foundation 服务器拥有。
    /// </summary>
    private static string CreateEndpoint()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return $"opc.tcp://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/methods";
    }

    /// <summary>
    /// 安装可发现的 Int32 输入与通用标量输出，回调可以返回嵌套值以验证编码失败隔离。
    /// </summary>
    private static void Install(UaServer server, UaMethodHandler handler, int outputRank = UaValueRanks.Scalar)
    {
        var method = new UaMethod(new[]
        {
            new Argument
            {
                Name = "Value",
                DataType = UaNodeIds.Int32,
                ValueRank = UaValueRanks.Scalar
            }
        }, new[]
        {
            new Argument
            {
                Name = "Result",
                DataType = UaNodeIds.BaseDataType,
                ValueRank = outputRank
            }
        }, handler);
        server.AddressSpace.AddMethod(UaNodeIds.ObjectsFolder, new UaNode(MethodId, NodeClass.Method,
            new UaQualifiedName(1, "Double"), new UaLocalizedText("Double"), method: method), InputId, OutputId);
    }

    /// <summary>
    /// 仅构造一项公开方法请求，Session 认证及请求关联由客户端生成入口提供。
    /// </summary>
    private static CallMethodRequest Request(int value)
    {
        return new CallMethodRequest
        {
            ObjectId = UaNodeIds.ObjectsFolder,
            MethodId = MethodId,
            InputArguments = new[] { new UaVariant(UaBuiltInType.Int32, value) }
        };
    }
}
