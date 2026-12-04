using System;
using System.Net.Http;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;
using TGateway.OpcUa.Https;

namespace TGateway.OpcUa.QuickStart;

/// <summary>以宿主拥有的TouchSocket消息管线执行真实HTTPS Binary发现，使用系统信任或显式离线测试根。</summary>
internal static class SampleHttpsBinary
{
    /// <summary>独立HTTPS服务器示例发布的业务节点，不使用裸标准数字身份。</summary>
    private static readonly UaNodeId ValueId = new("HttpsSampleValue", 1);

    /// <summary>在原端点发现并可选验证显式Session；示例根只影响本客户端，不安装到系统或覆盖主机名校验。</summary>
    internal static async Task RunAsync(string endpoint, string? trustRootPath, CancellationToken token,
        bool openSession = false, bool managedSession = false)
    {
        using var root = trustRootPath == null ? null : X509CertificateLoader.LoadCertificateFromFile(trustRootPath);
        using var handler = new UaTouchSocketHttpHandler(new(endpoint, UriKind.Absolute), new() { TrustedRoot = root });
        using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        if (managedSession)
        {
            await RunManagedSessionAsync(endpoint, http, token);
            return;
        }
        await using var transport = new UaHttpsTransport(new Uri(endpoint, UriKind.Absolute), http,
            new() { Limits = new UaEncodingLimits(1024 * 1024, 256 * 1024) });
        var response = await transport.GetEndpointsAsync(new GetEndpointsRequest { EndpointUrl = endpoint }, token);
        var endpoints = response.Endpoints;
        if (endpoints == null || endpoints.Length == 0) throw new InvalidOperationException("The HTTPS discovery endpoint returned no application endpoints.");
        foreach (var discovered in endpoints)
            Console.WriteLine($"HTTPS Binary discovered: {discovered.EndpointUrl}; {discovered.SecurityMode}; {discovered.SecurityPolicyUri}");
        if (openSession) await RunSessionAsync(transport, endpoint, endpoints, token);
    }

    /// <summary>显式创建、激活、读写及关闭Session，并验证关闭令牌失效；不包含自动重连或失败副作用重放。</summary>
    internal static async Task RunSessionAsync(UaHttpsTransport transport, string endpoint, EndpointDescription[] endpoints, CancellationToken token,
        UaServiceMessageEncoding encoding = UaServiceMessageEncoding.Binary, UaHttpServiceMapping mapping = UaHttpServiceMapping.Message)
    {
        var profile = mapping == UaHttpServiceMapping.WebApi ? UaWebApiCatalog.ProfileUri
            : encoding == UaServiceMessageEncoding.Json ? UaHttpsServerTransport.JsonTransportProfileUri : UaHttpsServerTransport.TransportProfileUri;
        var format = mapping == UaHttpServiceMapping.WebApi ? "WebApi" : encoding == UaServiceMessageEncoding.Json ? "JSON" : "Binary";
        var description = Array.Find(endpoints, item => item.EndpointUrl == endpoint && item.SecurityMode == MessageSecurityMode.None
            && item.SecurityPolicyUri == UaSecurityPolicies.None && item.TransportProfileUri == profile)
            ?? throw new InvalidOperationException("The server did not publish the expected HTTPS None/TLS endpoint.");
        var policy = Array.Find(description.UserIdentityTokens ?? Array.Empty<UserTokenPolicy>(), item => item.TokenType == UserTokenType.Anonymous
            && (string.IsNullOrEmpty(item.SecurityPolicyUri) || item.SecurityPolicyUri == UaSecurityPolicies.None))
            ?? throw new InvalidOperationException("The example requires a published anonymous identity policy.");
        var session = await transport.CreateSessionAsync(new CreateSessionRequest
        {
            ClientDescription = new() { ApplicationUri = "urn:TGateway.OpcUa:HttpsSampleClient", ApplicationType = ApplicationType.Client },
            EndpointUrl = endpoint, RequestedSessionTimeout = 60000
        }, token);
        var read = new ReadRequest { RequestHeader = new() { AuthenticationToken = session.AuthenticationToken },
            NodesToRead = new[] { new ReadValueId { NodeId = ValueId, AttributeId = UaAttributeIds.Value } } };
        try
        {
            await transport.ActivateSessionAsync(new ActivateSessionRequest
            {
                RequestHeader = new() { AuthenticationToken = session.AuthenticationToken },
                UserIdentityToken = UaMessageEncoding.EncodeExtension(new AnonymousIdentityToken { PolicyId = policy.PolicyId })
            }, token);
            var before = await ReadValueAsync(transport, read, token);
            var next = checked(before + 1);
            var written = await transport.WriteAsync(new WriteRequest
            {
                RequestHeader = new() { AuthenticationToken = session.AuthenticationToken },
                NodesToWrite = new[] { new WriteValue { NodeId = ValueId, AttributeId = UaAttributeIds.Value, Value = new(UaVariant.FromInt32(next)) } }
            }, token);
            if (written.Results is not { Length: 1 } || written.Results[0] != UaStatusCodes.Good)
                throw new InvalidOperationException("The HTTPS value write did not succeed.");
            var after = await ReadValueAsync(transport, read, token);
            if (after != next) throw new InvalidOperationException("The HTTPS value did not retain the write.");
            Console.WriteLine($"HTTPS {format} session read/write: {ValueId}; before={before}; after={after}");
        }
        finally
        {
            await transport.CloseSessionAsync(new CloseSessionRequest { RequestHeader = new() { AuthenticationToken = session.AuthenticationToken },
                DeleteSubscriptions = true }, token);
        }
        try { await transport.ReadAsync(read, token); }
        catch (UaException error) when (error.StatusCode == UaStatusCodes.BadSessionIdInvalid)
        {
            Console.WriteLine($"HTTPS {format} session closed: the retired authentication token was rejected.");
            return;
        }
        throw new InvalidOperationException("The HTTPS server accepted a retired authentication token.");
    }

    /// <summary>逐项状态必须成功且结果恰好一个Int32，避免只凭HTTP成功误报业务读写通过。</summary>
    private static async Task<int> ReadValueAsync(IUaServiceTransport transport, ReadRequest request, CancellationToken token)
    {
        var response = await transport.ReadAsync(request, token);
        if (response.Results is not { Length: 1 } || response.Results[0].StatusCode != UaStatusCodes.Good
            || response.Results[0].Value is not { } value || value.Type != UaBuiltInType.Int32)
            throw new InvalidOperationException("The HTTPS value read did not return one successful Int32.");
        return value.GetInt32();
    }

    /// <summary>TLS与mTLS示例共用原会话再激活、读写及关闭流程，业务无需手动填Token，退休句柄明确拒绝。</summary>
    internal static async Task RunManagedSessionAsync(string endpoint, HttpClient http, CancellationToken token, UaHttpsClientOptions? options = null)
    {
        var format = options?.Transport.ServiceMapping == UaHttpServiceMapping.WebApi ? "WebApi"
            : options?.Transport.MessageEncoding == UaServiceMessageEncoding.Json ? "JSON" : "Binary";
        await using var client = new UaHttpsClient(new(endpoint, UriKind.Absolute), http,
            options ?? new() { Transport = new() { Limits = new(1024 * 1024, 256 * 1024) } });
        await client.OpenSessionAsync(token);
        var captured = client.CaptureSession();
        var authentication = client.AuthenticationToken;
        var sessionId = client.SessionId;
        var read = new ReadRequest { NodesToRead = new[] { new ReadValueId { NodeId = ValueId, AttributeId = UaAttributeIds.Value } } };
        try
        {
            var before = await ReadValueAsync(captured, read, token);
            var activation = await client.ReactivateSessionAsync(token);
            if (activation.ResponseHeader.ServiceResult != UaStatusCodes.Good || client.AuthenticationToken != authentication || client.SessionId != sessionId)
                throw new InvalidOperationException("The managed HTTPS reactivation did not preserve the original session.");
            if (await ReadValueAsync(captured, read, token) != before)
                throw new InvalidOperationException("The original HTTPS session handle changed after reactivation.");
            Console.WriteLine($"HTTPS {format} managed reactivation retained the original session and authentication token.");
            var next = checked(before + 1);
            var write = await captured.WriteAsync(new() { NodesToWrite = new[] {
                new WriteValue { NodeId = ValueId, AttributeId = UaAttributeIds.Value, Value = new(UaVariant.FromInt32(next)) } } }, token);
            if (write.Results is not { Length: 1 } || write.Results[0] != UaStatusCodes.Good)
                throw new InvalidOperationException("The managed HTTPS write did not succeed.");
            var after = await ReadValueAsync(client, read, token);
            if (after != next) throw new InvalidOperationException("The managed HTTPS value did not retain the write.");
            Console.WriteLine($"HTTPS {format} managed session read/write: {ValueId}; before={before}; after={after}");
        }
        finally { await client.CloseSessionAsync(token); }
        try { await captured.ReadAsync(read, token); }
        catch (UaException error) when (error.StatusCode == UaStatusCodes.BadSessionClosed)
        {
            Console.WriteLine($"HTTPS {format} managed session closed: the retired session handle was rejected.");
            return;
        }
        throw new InvalidOperationException("The managed HTTPS client accepted a retired session handle.");
    }
}
