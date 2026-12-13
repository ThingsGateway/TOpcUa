using System;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>HTTPS Binary、JSON与WebApi共用已确认服务错误的语义，传输及转换错误保持未知。</summary>
public sealed class HttpsServiceErrorTests
{
    /// <summary>JSON只用标准命名空间，错误分类不依赖运行时注册或服务器元数据。</summary>
    private static readonly UaTextEncodingContext Context = new(new[] { UaBinarySchema.UaNamespaceUri });

    /// <summary>坏服务结果在完整解码之后被确认；畸形或错句柄即使携带坏状态也不能被确认。</summary>
    [TestCase(false, false, false, "valid")]
    [TestCase(false, false, true, "valid")]
    [TestCase(true, false, false, "valid")]
    [TestCase(true, false, true, "valid")]
    [TestCase(true, true, false, "valid")]
    [TestCase(true, true, true, "valid")]
    [TestCase(false, false, false, "wrong-handle")]
    [TestCase(false, false, true, "wrong-handle")]
    [TestCase(true, false, false, "wrong-handle")]
    [TestCase(true, false, true, "wrong-handle")]
    [TestCase(true, true, false, "wrong-handle")]
    [TestCase(true, true, true, "wrong-handle")]
    [TestCase(false, false, false, "truncated")]
    [TestCase(false, false, true, "truncated")]
    [TestCase(true, false, false, "truncated")]
    [TestCase(true, false, true, "truncated")]
    [TestCase(true, true, false, "truncated")]
    [TestCase(true, true, true, "truncated")]
    [TestCase(false, false, false, "trailing")]
    [TestCase(false, false, true, "trailing")]
    [TestCase(true, false, false, "trailing")]
    [TestCase(true, false, true, "trailing")]
    [TestCase(true, true, false, "trailing")]
    [TestCase(true, true, true, "trailing")]
    public async Task ClassificationRequiresCompleteVerifiedResponse(bool json, bool webApi, bool fault, string failure)
    {
        var calls = 0;
        using var handler = new HttpsBinaryHandler(async (message, cancellationToken) =>
        {
            var request = DecodeRequest(await message.Content!.ReadAsByteArrayAsync(cancellationToken), json, webApi);
            var header = new ResponseHeader
            {
                RequestHandle = request.RequestHeader.RequestHandle,
                ServiceResult = ++calls == 1 ? UaStatusCodes.BadNotSupported : UaStatusCodes.Good
            };
            if (calls == 1 && failure == "wrong-handle") header.RequestHandle++;
            IUaServiceResponse response = calls == 1 && fault ? new ServiceFault { ResponseHeader = header }
                : new GetEndpointsResponse { ResponseHeader = header, Endpoints = Array.Empty<EndpointDescription>() };
            var body = json ? UaJsonEncoding.EncodeMessage(response, Context, options: webApi ? UaWebApiCatalog.JsonOptions : null,
                    includeTypeId: webApi ? false : null)
                : UaMessageEncoding.EncodeMessage(response);
            if (calls == 1 && failure == "truncated") Array.Resize(ref body, body.Length - 1);
            else if (calls == 1 && failure == "trailing")
            {
                Array.Resize(ref body, body.Length + 1);
                body[^1] = json ? (byte)'x' : byte.MaxValue;
            }
            var reply = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };
            reply.Content.Headers.ContentType = new(webApi ? "application/json" : json ? "application/opcua+uajson" : "application/octet-stream");
            return reply;
        });
        using var http = new HttpsTestClient(handler);
        await using var transport = new UaHttpsTransport(new Uri("https://ua.example.test/service"), http, new()
        {
            MessageEncoding = json ? UaServiceMessageEncoding.Json : UaServiceMessageEncoding.Binary,
            ServiceMapping = webApi ? UaHttpServiceMapping.WebApi : UaHttpServiceMapping.Message,
            JsonContext = Context,
            MaximumPendingRequests = 1
        });
        var error = await Assert.ThrowsAsync<UaException>(async () => await transport.GetEndpointsAsync(new()));
        Assert.That(error!.IsServiceResponse, Is.EqualTo(failure == "valid"));
        Assert.That(error.StatusCode, Is.EqualTo(failure == "valid" ? UaStatusCodes.BadNotSupported : UaStatusCodes.BadDecodingError));
        var next = await transport.GetEndpointsAsync(new());
        Assert.That(next.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(calls, Is.EqualTo(2));
    }

    /// <summary>HTTP状态和用户转换器生成的失败都不属于对端发送的坏服务状态。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task LocalOrHttpFailureIsNotConfirmed(bool converter)
    {
        using var handler = new HttpsBinaryHandler(async (message, cancellationToken) =>
        {
            var request = DecodeRequest(await message.Content!.ReadAsByteArrayAsync(cancellationToken), true, false);
            var reply = new HttpResponseMessage(converter ? HttpStatusCode.OK : HttpStatusCode.Forbidden)
            {
                Content = new ByteArrayContent(UaJsonEncoding.EncodeMessage(new GetEndpointsResponse
                {
                    ResponseHeader = new() { RequestHandle = request.RequestHeader.RequestHandle },
                    Endpoints = Array.Empty<EndpointDescription>()
                }, Context))
            };
            reply.Content.Headers.ContentType = new("application/opcua+uajson");
            return reply;
        });
        using var http = new HttpsTestClient(handler);
        await using var transport = new UaHttpsTransport(new Uri("https://ua.example.test/service"), http,
            new() { MessageEncoding = UaServiceMessageEncoding.Json, JsonContext = Context });
        var error = await Assert.ThrowsAsync<UaException>(async () =>
        {
            if (!converter) await transport.GetEndpointsAsync(new());
            else await transport.InvokeAsync(new GetEndpointsRequest(), UaProtocolCodec.ReadGetEndpointsResponse,
                static response => new GetEndpointsResponse
                {
                    ResponseHeader = new()
                    {
                        RequestHandle = response.ResponseHeader.RequestHandle,
                        ServiceResult = UaStatusCodes.BadNotSupported
                    }
                });
        });
        Assert.That(error!.IsServiceResponse, Is.False);
        Assert.That(error.StatusCode, Is.EqualTo(converter ? UaStatusCodes.BadNotSupported : UaStatusCodes.BadUserAccessDenied));
    }

    /// <summary>Binary公开委托修改原文状态时与JSON转换器一致，不能把本地错误标为服务端确认。</summary>
    [TestCase("good")]
    [TestCase("different-status")]
    [TestCase("wrong-handle")]
    [TestCase("truncated")]
    [TestCase("trailing")]
    public async Task BinaryDecoderCannotCreateConfirmedBadStatus(string payload)
    {
        uint handle = 0;
        using var handler = new HttpsBinaryHandler(async (message, cancellationToken) =>
        {
            var request = DecodeRequest(await message.Content!.ReadAsByteArrayAsync(cancellationToken), false, false);
            handle = request.RequestHeader.RequestHandle;
            var body = UaMessageEncoding.EncodeMessage(new GetEndpointsResponse
            {
                ResponseHeader = new()
                {
                    RequestHandle = payload == "wrong-handle" ? handle + 1 : handle,
                    ServiceResult = payload == "good" ? UaStatusCodes.Good : UaStatusCodes.BadNotSupported
                }
            });
            if (payload == "truncated") Array.Resize(ref body, body.Length - 1);
            if (payload == "trailing") Array.Resize(ref body, body.Length + 1);
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };
            response.Content.Headers.ContentType = new("application/octet-stream");
            return response;
        });
        using var http = new HttpsTestClient(handler);
        await using var transport = new UaHttpsTransport(new Uri("https://ua.example.test/service"), http, new());
        var returnedStatus = payload == "different-status" ? UaStatusCodes.BadUserAccessDenied : UaStatusCodes.BadNotSupported;
        var error = await Assert.ThrowsAsync<UaException>(async () => await transport.InvokeAsync(new GetEndpointsRequest(),
            (ref UaBinaryReader source) =>
            {
                source.ReadRaw(source.Remaining);
                return new GetEndpointsResponse
                {
                    ResponseHeader = new() { RequestHandle = handle, ServiceResult = returnedStatus }
                };
            }));
        Assert.That(error!.StatusCode, Is.EqualTo(returnedStatus));
        Assert.That(error.IsServiceResponse, Is.False);
    }

    /// <summary>解码真实发出的请求以取得动态句柄，不在夹具里假定客户端分配顺序。</summary>
    private static GetEndpointsRequest DecodeRequest(byte[] body, bool json, bool webApi)
    {
        if (json)
            return (GetEndpointsRequest)(webApi ? UaJsonEncoding.DecodeMessage(body,
                new UaNodeId(UaDataTypeIds.GetEndpointsRequest), Context) : UaJsonEncoding.DecodeMessage(body, Context));
        var reader = new UaBinaryReader(body.AsSpan());
        Assert.That(reader.ReadNodeId(), Is.EqualTo(new UaNodeId(UaBinaryEncodingIds.GetEndpointsRequest)));
        return UaProtocolCodec.ReadGetEndpointsRequest(ref reader);
    }
}
