using System;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Https;
using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.QuickStart;

/// <summary>三个原生TouchSocket WSS映射使用同一公开源生成服务，读写后关闭Session并验证旧捕获失效。</summary>
internal static class SampleWebSocket
{
    /// <summary>配套独立TLS服务器发布的业务变量，标准属性和状态均使用生成常量。</summary>
    private static readonly UaNodeId ValueId = new("HttpsSampleValue", 1);

    /// <summary>示例固定真实服务器的命名空间目录；连接其它服务器时须提供其实际目录快照。</summary>
    private static readonly UaTextEncodingContext Context = new(new[] { UaBinarySchema.UaNamespaceUri, "urn:TGateway.OpcUa:HttpsSample" });

    /// <summary>TLS根只属于本次连接，不修改系统信任；两种JSON映射复用完整托管Session，UACP保留原UA客户端。</summary>
    internal static async Task RunAsync(string endpoint, string? rootPath, string protocol, CancellationToken token)
    {
        using var root = rootPath == null ? null : X509CertificateLoader.LoadCertificateFromFile(rootPath);
        var tls = new UaWebSocketClientOptions { TrustedRoot = root };
        if (protocol == UaWebSocketProfiles.UacpSubProtocol)
        {
            await using var client = new UaClient { ApplicationUri = "urn:TGateway.OpcUa:WebSocketSampleClient" };
            await client.ConnectWebSocketAsync(endpoint, tls, token); await client.OpenSessionAsync(token);
            var captured = client.CaptureSession();
            await VerifyValuesAsync(captured, token); await client.CloseSessionAsync(new() { DeleteSubscriptions = true }, token);
            await VerifyClosedAsync(captured, token);
        }
        else
        {
            await using var client = new UaWebSocketJsonClient(endpoint,
                new() { Transport = new() { MessageEncoding = UaServiceMessageEncoding.Json, JsonContext = Context } }, tls, protocol);
            await client.OpenSessionAsync(token);
            var captured = client.CaptureSession();
            await VerifyValuesAsync(captured, token); await client.ReactivateSessionAsync(token);
            if ((await captured.ReadAsync(Read(), token)).Results![0].Value!.Value.GetInt32() != 43)
                throw new InvalidOperationException("The WSS reactivation lost the written value.");
            await client.CloseSessionAsync(token); await VerifyClosedAsync(captured, token);
        }
        Console.WriteLine($"PASS: {protocol} used native TouchSocket WSS, preserved 42 -> 43 and rejected the closed session.");
    }

    /// <summary>逐项状态、准确Int32和值均核对，服务成功不能掩盖坏变量或错误类型。</summary>
    private static async Task VerifyValuesAsync(IUaServiceTransport transport, CancellationToken token)
    {
        var before = await transport.ReadAsync(Read(), token);
        if (before.Results is not { Length: 1 } || before.Results[0].StatusCode != UaStatusCodes.Good
            || before.Results[0].Value!.Value.GetInt32() != 42)
            throw new InvalidOperationException("The WSS sample did not read its initial Int32 value.");
        var write = await transport.WriteAsync(new() { NodesToWrite = new[] { new WriteValue { NodeId = ValueId,
            AttributeId = UaAttributeIds.Value, Value = new(UaVariant.FromInt32(43)) } } }, token);
        var after = await transport.ReadAsync(Read(), token);
        if (write.Results is not { Length: 1 } || write.Results[0] != UaStatusCodes.Good || after.Results is not { Length: 1 }
            || after.Results[0].StatusCode != UaStatusCodes.Good || after.Results[0].Value!.Value.GetInt32() != 43)
            throw new InvalidOperationException("The WSS sample did not preserve the successful write.");
    }

    /// <summary>关闭后的原认证代次必须准确拒绝，不能悄悄建立会话或借用后继身份。</summary>
    private static async Task VerifyClosedAsync(IUaServiceTransport transport, CancellationToken token)
    {
        try { await transport.ReadAsync(Read(), token); }
        catch (UaException error) when (error.StatusCode == UaStatusCodes.BadSessionClosed) { return; }
        throw new InvalidOperationException("The WSS sample accepted a closed session capture.");
    }

    /// <summary>读取配套示例的完整Value属性，响应类型由源生成代理静态决定。</summary>
    private static ReadRequest Read() => new() { NodesToRead = new[] { new ReadValueId { NodeId = ValueId, AttributeId = UaAttributeIds.Value } } };
}
