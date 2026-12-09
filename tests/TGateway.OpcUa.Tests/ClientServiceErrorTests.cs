using System;
using System.Buffers;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>只有完整解码且与当前请求关联的坏服务响应才能声明结果已确认。</summary>
public sealed class ClientServiceErrorTests
{
    /// <summary>线上请求与响应关联的固定测试身份，与安全通道和Token分开。</summary>
    private const uint RequestHandle = 37;

    /// <summary>连续和分段输入的两种坏服务回复均须通过句柄、尾部和状态校验后再标记。</summary>
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public void VerifiedBadServiceResultIsConfirmed(bool fault, bool segmented)
    {
        var body = Encode(fault, RequestHandle, UaStatusCodes.BadNotSupported);
        var error = DecodeError(body, segmented);
        Assert.Multiple(() =>
        {
            Assert.That(error.StatusCode, Is.EqualTo(UaStatusCodes.BadNotSupported));
            Assert.That(error.IsServiceResponse, Is.True);
        });
    }

    /// <summary>坏状态不能覆盖响应本身的截断、尾随或关联错误，所有非法回复均保持未知结果。</summary>
    [TestCase(false, false, "wrong-handle")]
    [TestCase(false, true, "wrong-handle")]
    [TestCase(true, false, "wrong-handle")]
    [TestCase(true, true, "wrong-handle")]
    [TestCase(false, false, "truncated")]
    [TestCase(false, true, "truncated")]
    [TestCase(true, false, "truncated")]
    [TestCase(true, true, "truncated")]
    [TestCase(false, false, "trailing")]
    [TestCase(false, true, "trailing")]
    [TestCase(true, false, "trailing")]
    [TestCase(true, true, "trailing")]
    [TestCase(true, false, "good-fault")]
    [TestCase(true, true, "good-fault")]
    public void MalformedBadResultIsNotConfirmed(bool fault, bool segmented, string failure)
    {
        var body = InvalidBody(fault, failure);
        var error = DecodeError(body, segmented);
        Assert.Multiple(() =>
        {
            Assert.That(error.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
            Assert.That(error.IsServiceResponse, Is.False);
        });
    }

    /// <summary>响应类型不属于目标请求时，即使其头包含相同句柄和坏状态也不能声明结果已确认。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void MismatchedServiceTypeIsNotConfirmed(bool segmented)
    {
        var body = UaMessageEncoding.EncodeMessage(new CreateSubscriptionResponse
        {
            ResponseHeader = new() { RequestHandle = RequestHandle, ServiceResult = UaStatusCodes.BadNotSupported }
        });
        var error = DecodeError(body, segmented);
        Assert.That(error.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(error.IsServiceResponse, Is.False);
    }

    /// <summary>实际TCP请求取得已确认服务错误后，继续使用同一连接返回下一个独立结果。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task ConfirmedServiceErrorPreservesFollowingRequest(bool fault)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient();
        await peer.ConnectAsync(client, timeout.Token);
        var pending = client.GetEndpointsAsync(new() { EndpointUrl = "failed-service" }, timeout.Token).AsTask();
        var request = await peer.ReadRequestAsync(timeout.Token);
        await peer.SendResponseBodyAsync(UaTcpMessageType.Message, request.RequestId,
            Encode(fault, request.Request.RequestHeader.RequestHandle, UaStatusCodes.BadNotSupported), timeout.Token);
        var error = await Assert.ThrowsAsync<UaException>(async () => await pending);
        Assert.That(error!.IsServiceResponse, Is.True);
        Assert.That(error.StatusCode, Is.EqualTo(UaStatusCodes.BadNotSupported));
        await VerifySuccessorAsync(client, peer, timeout.Token);
    }

    /// <summary>实际TCP的非法正文只生成解码错误，不能因头中的坏状态向调用方谎报已确认结果。</summary>
    [TestCase(false, "wrong-handle")]
    [TestCase(true, "wrong-handle")]
    [TestCase(false, "truncated")]
    [TestCase(true, "truncated")]
    [TestCase(false, "trailing")]
    [TestCase(true, "trailing")]
    public async Task MalformedWireResponseRemainsUnconfirmed(bool fault, string failure)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient();
        await peer.ConnectAsync(client, timeout.Token);
        var pending = client.GetEndpointsAsync(new() { EndpointUrl = "invalid-service" }, timeout.Token).AsTask();
        var request = await peer.ReadRequestAsync(timeout.Token);
        var body = InvalidBody(fault, failure, request.Request.RequestHeader.RequestHandle);
        await peer.SendResponseBodyAsync(UaTcpMessageType.Message, request.RequestId, body, timeout.Token);
        var error = await Assert.ThrowsAsync<UaException>(async () => await pending);
        Assert.That(error!.IsServiceResponse, Is.False);
        Assert.That(error.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        await VerifySuccessorAsync(client, peer, timeout.Token);
    }

    /// <summary>无服务回复的真实连接关闭保持未知结果，不把传输错误标记为服务拒绝。</summary>
    [Test]
    public async Task TransportClosureIsNotAServiceResponse()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient();
        await peer.ConnectAsync(client, timeout.Token);
        var pending = client.GetEndpointsAsync(new(), timeout.Token).AsTask();
        await peer.ReadRequestAsync(timeout.Token);
        peer.CloseConnection();
        var error = await Assert.ThrowsAsync<UaException>(async () => await pending.WaitAsync(timeout.Token));
        Assert.That(error!.IsServiceResponse, Is.False);
        Assert.That(error.StatusCode, Is.EqualTo(UaStatusCodes.BadSecureChannelClosed));
    }

    /// <summary>自定义解码器抛出的协议异常保留身份，不被SDK替换或提升为已验证服务错误。</summary>
    [Test]
    public async Task CustomDecoderFailureKeepsItsOriginalClassification()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient();
        await peer.ConnectAsync(client, timeout.Token);
        var expected = new UaException(UaStatusCodes.BadNotSupported, "The custom decoder rejected the body.");
        var pending = client.InvokeAsync<GetEndpointsResponse>(new GetEndpointsRequest(),
            (ref UaBinaryReader reader) => throw expected, timeout.Token).AsTask();
        await peer.ReplyEndpointsAsync(await peer.ReadRequestAsync(timeout.Token), timeout.Token);
        var error = await Assert.ThrowsAsync<UaException>(async () => await pending);
        Assert.That(error, Is.SameAs(expected));
        Assert.That(error!.IsServiceResponse, Is.False);
        await VerifySuccessorAsync(client, peer, timeout.Token);
    }

    /// <summary>本地委托即使吃完全部字节并返回坏状态，也不能替损坏或状态不同的原文确认服务错误。</summary>
    [TestCase(false, "good")]
    [TestCase(true, "good")]
    [TestCase(false, "different-status")]
    [TestCase(true, "different-status")]
    [TestCase(false, "wrong-handle")]
    [TestCase(true, "wrong-handle")]
    [TestCase(false, "truncated")]
    [TestCase(true, "truncated")]
    [TestCase(false, "trailing")]
    [TestCase(true, "trailing")]
    public void LocalDecoderCannotConfirmChangedWireFailure(bool segmented, string payload)
    {
        var body = Encode(false, payload == "wrong-handle" ? RequestHandle + 1 : RequestHandle,
            payload == "good" ? UaStatusCodes.Good : UaStatusCodes.BadNotSupported);
        if (payload == "truncated") Array.Resize(ref body, body.Length - 1);
        if (payload == "trailing") Array.Resize(ref body, body.Length + 1);
        var returnedStatus = payload == "different-status" ? UaStatusCodes.BadUserAccessDenied : UaStatusCodes.BadNotSupported;
        var first = new UaMessageSegment(body.AsMemory(0, 3), 0);
        var last = first.Append(body.AsMemory(3));
        var reader = segmented ? new UaBinaryReader(new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length))
            : new UaBinaryReader(body.AsSpan());
        try
        {
            UaClient.DecodeResponse(ref reader, UaBinaryEncodingIds.GetEndpointsRequest, RequestHandle,
                (ref UaBinaryReader source) =>
                {
                    source.ReadRaw(source.Remaining);
                    return new GetEndpointsResponse
                    {
                        ResponseHeader = new() { RequestHandle = RequestHandle, ServiceResult = returnedStatus }
                    };
                });
            Assert.Fail("The local bad response unexpectedly succeeded.");
        }
        catch (UaException error)
        {
            Assert.That(error.StatusCode, Is.EqualTo(returnedStatus));
            Assert.That(error.IsServiceResponse, Is.False);
        }
    }

    /// <summary>实际TCP的自定义解码结果不能把成功或另一错误改成已确认的失败，后继请求仍可成功。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task CustomDecoderCannotCreateConfirmedBadStatus(bool wireFailure)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var peer = new UaTcpTestServer();
        await using var client = new UaClient();
        await peer.ConnectAsync(client, timeout.Token);
        var pending = client.InvokeAsync(new GetEndpointsRequest(), static (ref UaBinaryReader source) =>
        {
            var response = UaProtocolCodec.ReadGetEndpointsResponse(ref source);
            response.ResponseHeader.ServiceResult = UaStatusCodes.BadUserAccessDenied;
            return response;
        }, timeout.Token).AsTask();
        var request = await peer.ReadRequestAsync(timeout.Token);
        await peer.SendResponseBodyAsync(UaTcpMessageType.Message, request.RequestId,
            Encode(false, request.Request.RequestHeader.RequestHandle,
                wireFailure ? UaStatusCodes.BadNotSupported : UaStatusCodes.Good), timeout.Token);
        var error = await Assert.ThrowsAsync<UaException>(async () => await pending);
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(error.IsServiceResponse, Is.False);
        await VerifySuccessorAsync(client, peer, timeout.Token);
    }

    /// <summary>从相同编码器取得合法正文，再只改变本用例负责的边界。</summary>
    private static byte[] InvalidBody(bool fault, string failure, uint requestHandle = RequestHandle)
    {
        var body = Encode(fault, failure == "wrong-handle" ? requestHandle + 1 : requestHandle,
            failure == "good-fault" ? UaStatusCodes.Good : UaStatusCodes.BadNotSupported);
        if (failure == "truncated") Array.Resize(ref body, body.Length - 1);
        else if (failure == "trailing") Array.Resize(ref body, body.Length + 1);
        return body;
    }

    /// <summary>用生成的标准服务模型构造完整坏响应，两种服务边界共用相同请求头。</summary>
    private static byte[] Encode(bool fault, uint requestHandle, uint status)
    {
        var header = new ResponseHeader { RequestHandle = requestHandle, ServiceResult = status };
        IUaServiceResponse response = fault ? new ServiceFault { ResponseHeader = header }
            : new GetEndpointsResponse { ResponseHeader = header, Endpoints = Array.Empty<EndpointDescription>() };
        return UaMessageEncoding.EncodeMessage(response);
    }

    /// <summary>调用真实共用响应解码内核，分段输入覆盖不同的读取路径。</summary>
    private static UaException DecodeError(byte[] body, bool segmented)
    {
        var first = new UaMessageSegment(body.AsMemory(0, 3), 0);
        var last = first.Append(body.AsMemory(3));
        var reader = segmented ? new UaBinaryReader(new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length))
            : new UaBinaryReader(body.AsSpan());
        try
        {
            UaClient.DecodeResponse(ref reader, UaBinaryEncodingIds.GetEndpointsRequest,
                RequestHandle, UaProtocolCodec.ReadGetEndpointsResponse);
        }
        catch (UaException error) { return error; }
        throw new AssertionException("The invalid response did not fail.");
    }

    /// <summary>后继请求检查同一物理连接仍能关联新句柄并返回完整结果。</summary>
    private static async Task VerifySuccessorAsync(UaClient client, UaTcpTestServer peer, CancellationToken cancellationToken)
    {
        const string marker = "service-error-successor";
        var pending = client.GetEndpointsAsync(new() { EndpointUrl = marker }, cancellationToken).AsTask();
        await peer.ReplyEndpointsAsync(await peer.ReadRequestAsync(cancellationToken), cancellationToken);
        Assert.That((await pending).Endpoints![0].EndpointUrl, Is.EqualTo(marker));
        Assert.That(client.Channel!.Online, Is.True);
    }
}
