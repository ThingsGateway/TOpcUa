using System;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.InteropIndependent;

/// <summary>通过生产公开入口在官方服务器的同一UASC创建额外匿名会话，应用证明独立使用BCL签验。</summary>
internal static class SharedChannelSessions
{
    /// <summary>RSA会话应用证明采用三十二字节独立挑战，不依赖驱动内部的生成参数。</summary>
    private const int SessionNonceLength = 32;
    /// <summary>Basic256Sha256及Aes128的标准RSA/SHA256签名算法身份。</summary>
    private const string RsaSha256SignatureUri = "http://www.w3.org/2001/04/xmldsig-more#rsa-sha256";
    /// <summary>Aes256策略采用独立的标准RSA-PSS/SHA256算法身份。</summary>
    private const string RsaPssSha256SignatureUri = "http://opcfoundation.org/UA/security/rsa-pss-sha2-256";

    /// <summary>默认Session与两个额外Session同时存活；逆序激活及独立关闭不能替换默认认证。</summary>
    internal static async Task VerifyAsync(UaClient client, UaNodeId valueId, CancellationToken cancellationToken)
    {
        var defaultToken = client.AuthenticationToken;
        var first = await CreateAsync(client, cancellationToken);
        var second = await CreateAsync(client, cancellationToken);
        if (first.SessionId == second.SessionId || first.AuthenticationToken == second.AuthenticationToken
            || first.AuthenticationToken == defaultToken || second.AuthenticationToken == defaultToken)
            throw new InvalidOperationException("The official server reused a live session identity.");
        var one = client.CreateSessionTransport(first.AuthenticationToken);
        var two = client.CreateSessionTransport(second.AuthenticationToken);
        await ActivateAsync(two, client, second, cancellationToken);
        await ActivateAsync(one, client, first, cancellationToken);
        await RequireValueAsync(one, valueId, cancellationToken);
        await RequireValueAsync(two, valueId, cancellationToken);
        await RequireValueAsync(client, valueId, cancellationToken);
        RequireGood((await one.CloseSessionAsync(new() { DeleteSubscriptions = true }, cancellationToken)).ResponseHeader.ServiceResult);
        await RequireClosedAsync(one, valueId, cancellationToken);
        await RequireValueAsync(two, valueId, cancellationToken);
        await RequireValueAsync(client, valueId, cancellationToken);
        RequireGood((await two.CloseSessionAsync(new() { DeleteSubscriptions = true }, cancellationToken)).ResponseHeader.ServiceResult);
        await RequireClosedAsync(two, valueId, cancellationToken);
        if (client.AuthenticationToken != defaultToken)
            throw new InvalidOperationException("Closing an explicit session changed the default session.");
        await RequireValueAsync(client, valueId, cancellationToken);
        Console.WriteLine("SharedChannelSessionVerification: independent client; independent close preserved Double 44.5.");
    }

    /// <summary>应用证书和随机挑战属于各自创建操作，服务端签名必须由受信服务器公钥独立验证。</summary>
    private static async Task<CreateSessionResponse> CreateAsync(UaClient client, CancellationToken cancellationToken)
    {
        var security = client.Security;
        var nonce = RandomNumberGenerator.GetBytes(SessionNonceLength);
        var certificate = security == null ? null : security.ApplicationCertificateChain.IsEmpty
            ? security.ApplicationCertificate.RawData : security.ApplicationCertificateChain.ToArray();
        var response = await client.CreateSessionTransport().CreateSessionAsync(new()
        {
            ClientDescription = new() { ApplicationUri = client.ApplicationUri, ApplicationType = ApplicationType.Client },
            EndpointUrl = client.Endpoint!.AbsoluteUri,
            SessionName = "SharedChannelSessions",
            ClientNonce = nonce,
            ClientCertificate = certificate,
            RequestedSessionTimeout = TimeSpan.FromMinutes(1).TotalMilliseconds
        }, cancellationToken);
        RequireGood(response.ResponseHeader.ServiceResult);
        if (response.SessionId.IsNull || response.AuthenticationToken.IsNull)
            throw new InvalidOperationException("The official server returned an empty session identity.");
        if (security != null)
        {
            var (algorithm, padding) = SignatureAlgorithm(security);
            using var peer = X509CertificateLoader.LoadCertificate(security.ServerCertificate.Span);
            using var key = peer.GetRSAPublicKey()!;
            if (response.ServerCertificate == null || !response.ServerCertificate.AsSpan().SequenceEqual(security.ServerCertificate.Span)
                || response.ServerNonce is not { Length: >= SessionNonceLength }
                || response.ServerSignature?.Algorithm != algorithm || response.ServerSignature.Signature == null
                || !key.VerifyData(certificate!.Concat(nonce).ToArray(), response.ServerSignature.Signature, HashAlgorithmName.SHA256, padding))
                throw new InvalidOperationException("The official server returned an invalid per-session application proof.");
        }
        return response;
    }

    /// <summary>每次应用签名使用该Session独占证书及挑战，匿名用户令牌从实际端点声明选择。</summary>
    private static async Task ActivateAsync(IUaServiceTransport transport, UaClient client, CreateSessionResponse created, CancellationToken cancellationToken)
    {
        var security = client.Security;
        var signature = new SignatureData();
        if (security != null)
        {
            var (algorithm, padding) = SignatureAlgorithm(security);
            using var key = security.ApplicationCertificate.GetRSAPrivateKey()!;
            signature = new()
            {
                Algorithm = algorithm,
                Signature = key.SignData(created.ServerCertificate!.Concat(created.ServerNonce!).ToArray(),
                HashAlgorithmName.SHA256, padding)
            };
        }
        var endpoint = created.ServerEndpoints!.Single(item => item.SecurityMode == (security?.SecurityMode ?? MessageSecurityMode.None)
            && item.SecurityPolicyUri == (security?.SecurityPolicyUri ?? UaSecurityPolicies.None));
        var anonymous = endpoint.UserIdentityTokens!.Single(item => item.TokenType == UserTokenType.Anonymous);
        var activated = await transport.ActivateSessionAsync(new()
        {
            ClientSignature = signature,
            UserIdentityToken = UaMessageEncoding.EncodeExtension(new AnonymousIdentityToken { PolicyId = anonymous.PolicyId })
        }, cancellationToken);
        RequireGood(activated.ResponseHeader.ServiceResult);
    }

    /// <summary>互操作矩阵的三个RSA/SHA256策略分别固定规范算法URI及PSS或PKCS1填充。</summary>
    private static (string Algorithm, RSASignaturePadding Padding) SignatureAlgorithm(UaClientSecurityOptions security)
        => security.SecurityPolicyUri switch
        {
            UaSecurityPolicies.Basic256Sha256 or UaSecurityPolicies.Aes128_Sha256_RsaOaep
                => (RsaSha256SignatureUri, RSASignaturePadding.Pkcs1),
            UaSecurityPolicies.Aes256_Sha256_RsaPss => (RsaPssSha256SignatureUri, RSASignaturePadding.Pss),
            _ => throw new InvalidOperationException("The shared-channel verification requires a declared RSA/SHA256 policy.")
        };

    /// <summary>关闭后的固定传输必须精确拒绝，不能把任意异常或其它会话的业务成功当作正确关闭。</summary>
    private static async Task RequireClosedAsync(IUaServiceTransport transport, UaNodeId valueId, CancellationToken cancellationToken)
    {
        try { await RequireValueAsync(transport, valueId, cancellationToken); }
        catch (UaException error) when (error.StatusCode == UaStatusCodes.BadSessionIdInvalid) { return; }
        throw new InvalidOperationException("The official server accepted a closed session token.");
    }

    /// <summary>逐项状态及准确Double共同证明该Session继续读取真实共享业务节点。</summary>
    private static async Task RequireValueAsync(IUaServiceTransport transport, UaNodeId valueId, CancellationToken cancellationToken)
    {
        var response = await transport.ReadAsync(new()
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { new ReadValueId { NodeId = valueId, AttributeId = UaAttributeIds.Value } }
        }, cancellationToken);
        RequireGood(response.ResponseHeader.ServiceResult);
        if (response.Results is not { Length: 1 } || response.Results[0].StatusCode != UaStatusCodes.Good || response.Results[0].Value?.GetDouble() != 44.5)
            throw new InvalidOperationException("The shared-channel session did not read Double 44.5.");
    }

    /// <summary>会话管理的服务头必须准确为Good，不能把Uncertain或逐项成功代替服务成功。</summary>
    private static void RequireGood(uint status)
    {
        if (status != UaStatusCodes.Good) throw new UaException(status, "The shared-channel service failed.");
    }
}
