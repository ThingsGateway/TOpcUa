using System;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

using OfficialCertificate = Opc.Ua.Security.Certificates.Certificate;

namespace TOpcUa.InteropReference;

/// <summary>
/// 使用官方服务模型、通道与独立 BCL 签名检查新服务器的会话关闭、到期、旧认证拒绝及同通道重建。
/// </summary>
internal static class OfficialSessionLifecycle
{
    /// <summary>
    /// 每次打开都核对新认证与真实业务值，过期清理分别由服务请求和直接创建触发。
    /// </summary>
    internal static async Task VerifyAsync(ITransportChannel channel, string endpoint, string? anonymousPolicyId,
        OfficialCertificate? clientCertificate, OfficialCertificate? serverCertificate, string policyUri, CancellationToken cancellationToken,
        UserIdentity? certificateIdentity = null)
    {
        var pending = await OpenAsync(channel, endpoint, anonymousPolicyId, clientCertificate, serverCertificate, policyUri, cancellationToken, false);
        await RequireStatusAsync(channel, pending.Token, StatusCodes.BadSessionNotActivated, cancellationToken);
        var pendingClose = await channel.SendRequestAsync(new CloseSessionRequest
        {
            RequestHeader = Header(pending.Token, 12),
            DeleteSubscriptions = true
        }, cancellationToken);
        RequireGood(pendingClose.ResponseHeader.ServiceResult);
        await RequireStatusAsync(channel, pending.Token, StatusCodes.BadSessionIdInvalid, cancellationToken);

        var closed = await OpenAsync(channel, endpoint, anonymousPolicyId, clientCertificate, serverCertificate, policyUri, cancellationToken, certificateIdentity: certificateIdentity);
        await ReadValueAsync(channel, closed.Token, cancellationToken);
        var close = await channel.SendRequestAsync(new CloseSessionRequest { RequestHeader = Header(closed.Token, 10), DeleteSubscriptions = true }, cancellationToken);
        RequireGood(close.ResponseHeader.ServiceResult);
        await RequireStatusAsync(channel, closed.Token, StatusCodes.BadSessionIdInvalid, cancellationToken);

        var expired = await OpenAsync(channel, endpoint, anonymousPolicyId, clientCertificate, serverCertificate, policyUri, cancellationToken, certificateIdentity: certificateIdentity);
        if (expired.Token == closed.Token)
            throw new InvalidOperationException("The server reused a closed session authentication token.");
        await ReadValueAsync(channel, expired.Token, cancellationToken);
        await Task.Delay(TimeSpan.FromMilliseconds(expired.Timeout + 200), cancellationToken);
        await RequireStatusAsync(channel, expired.Token, StatusCodes.BadSessionClosed, cancellationToken);
        await RequireStatusAsync(channel, expired.Token, StatusCodes.BadSessionIdInvalid, cancellationToken);

        var idle = await OpenAsync(channel, endpoint, anonymousPolicyId, clientCertificate, serverCertificate, policyUri, cancellationToken, certificateIdentity: certificateIdentity);
        await Task.Delay(TimeSpan.FromMilliseconds(idle.Timeout + 200), cancellationToken);
        var fresh = await OpenAsync(channel, endpoint, anonymousPolicyId, clientCertificate, serverCertificate, policyUri, cancellationToken, certificateIdentity: certificateIdentity);
        if (fresh.Token == idle.Token || fresh.Token == expired.Token)
            throw new InvalidOperationException("The server reused an expired session authentication token.");
        await RequireStatusAsync(channel, idle.Token, StatusCodes.BadSessionIdInvalid, cancellationToken);
        await ReadValueAsync(channel, fresh.Token, cancellationToken);
        var final = await channel.SendRequestAsync(new CloseSessionRequest { RequestHeader = Header(fresh.Token, 11), DeleteSubscriptions = true }, cancellationToken);
        RequireGood(final.ResponseHeader.ServiceResult);
        await VerifySharedSessionsAsync(channel, endpoint, anonymousPolicyId, clientCertificate, serverCertificate, policyUri,
            cancellationToken, certificateIdentity);
        Console.WriteLine("PASS: official UA Client validated unactivated session close, closed and expired authentication, direct expiration reclamation and same-channel session recreation.");
    }

    /// <summary>官方原始服务真实提交匿名Sign跨通道激活，拒绝不得消费原挑战或破坏原连接，目标仍可建立新会话。</summary>
    internal static async Task VerifyAnonymousSignRefusalAsync(ITransportChannel original, NodeId token, ByteString nonce,
        EndpointDescription endpoint, OfficialCertificate clientCertificate, OfficialCertificate serverCertificate,
        ICertificateValidatorEx validator, CancellationToken cancellationToken)
    {
        using var target = new TcpTransportChannel(new ReferenceTelemetry());
        await target.OpenAsync(new Uri(endpoint.EndpointUrl!), new TransportChannelSettings
        {
            Description = endpoint,
            Configuration = EndpointConfiguration.Create(),
            ClientCertificate = clientCertificate,
            ServerCertificate = serverCertificate,
            CertificateValidator = validator,
            Factory = EncodeableFactory.Create()
        }, cancellationToken);
        var signature = SignChallenge(clientCertificate, endpoint.ServerCertificate, nonce, endpoint.SecurityPolicyUri!);
        var policy = endpoint.UserIdentityTokens.Memory.ToArray().Single(item => item.TokenType == UserTokenType.Anonymous);
        var identity = new ExtensionObject(new AnonymousIdentityToken { PolicyId = policy.PolicyId });
        await RequireActivationStatusAsync(target, token, signature, identity, StatusCodes.BadIdentityChangeNotSupported, cancellationToken);
        await ReadValueAsync(original, token, cancellationToken);
        var reactivated = (ActivateSessionResponse)await original.SendRequestAsync(new ActivateSessionRequest
        {
            RequestHeader = Header(token, 41),
            ClientSignature = signature,
            UserIdentityToken = identity
        }, cancellationToken);
        RequireGood(reactivated.ResponseHeader.ServiceResult);
        if (reactivated.ServerNonce.IsEmpty || reactivated.ServerNonce.Memory.Span.SequenceEqual(nonce.Memory.Span))
            throw new InvalidOperationException("The refused anonymous Sign migration consumed or failed to rotate the original challenge.");
        await ReadValueAsync(original, token, cancellationToken);
        var fresh = await OpenAsync(target, endpoint.EndpointUrl!, policy.PolicyId, clientCertificate, serverCertificate,
            endpoint.SecurityPolicyUri!, cancellationToken);
        if (fresh.Token == token)
            throw new InvalidOperationException("The refused anonymous Sign target reused the original authentication token.");
        await ReadValueAsync(target, fresh.Token, cancellationToken);
        RequireGood((await target.SendRequestAsync(new CloseSessionRequest
        {
            RequestHeader = Header(fresh.Token, 42),
            DeleteSubscriptions = true
        }, cancellationToken)).ResponseHeader.ServiceResult);
        await target.CloseAsync(cancellationToken);
        Console.WriteLine("AnonymousSignRecoveryVerification: official client; exact refusal and preserved original session passed.");
    }

    /// <summary>官方通道同时拥有两个独立Session，关闭第一方后第二方必须继续读回原业务值。</summary>
    private static async Task VerifySharedSessionsAsync(ITransportChannel channel, string endpoint, string? policyId,
        OfficialCertificate? clientCertificate, OfficialCertificate? serverCertificate, string policyUri, CancellationToken cancellationToken,
        UserIdentity? certificateIdentity)
    {
        var first = await OpenAsync(channel, endpoint, policyId, clientCertificate, serverCertificate, policyUri,
            cancellationToken, certificateIdentity: certificateIdentity, requestedTimeout: TimeSpan.FromMinutes(1).TotalMilliseconds);
        var second = await OpenAsync(channel, endpoint, policyId, clientCertificate, serverCertificate, policyUri,
            cancellationToken, certificateIdentity: certificateIdentity, requestedTimeout: TimeSpan.FromMinutes(1).TotalMilliseconds);
        if (first.Token == second.Token)
            throw new InvalidOperationException("Two simultaneous sessions share an authentication token.");
        await ReadValueAsync(channel, first.Token, cancellationToken);
        await ReadValueAsync(channel, second.Token, cancellationToken);
        RequireGood((await channel.SendRequestAsync(new CloseSessionRequest
        {
            RequestHeader = Header(first.Token, 30),
            DeleteSubscriptions = true
        }, cancellationToken)).ResponseHeader.ServiceResult);
        await RequireStatusAsync(channel, first.Token, StatusCodes.BadSessionIdInvalid, cancellationToken);
        await ReadValueAsync(channel, second.Token, cancellationToken);
        RequireGood((await channel.SendRequestAsync(new CloseSessionRequest
        {
            RequestHeader = Header(second.Token, 31),
            DeleteSubscriptions = true
        }, cancellationToken)).ResponseHeader.ServiceResult);
        await RequireStatusAsync(channel, second.Token, StatusCodes.BadSessionIdInvalid, cancellationToken);
        Console.WriteLine("SharedChannelSessionVerification: official client; independent close preserved Double 44.5.");
    }

    /// <summary>
    /// 新 nonce、会话签名和身份由官方模型与 BCL 真实消费；可停在创建阶段验证未激活关闭，短期限只影响当前验收会话。
    /// </summary>
    private static async Task<(NodeId Token, double Timeout)> OpenAsync(ITransportChannel channel, string endpoint, string? policyId,
        OfficialCertificate? clientCertificate, OfficialCertificate? serverCertificate, string policyUri, CancellationToken cancellationToken, bool activate = true,
        UserIdentity? certificateIdentity = null, double requestedTimeout = 1000)
    {
        var nonce = RandomNumberGenerator.GetBytes(32);
        var created = (CreateSessionResponse)await channel.SendRequestAsync(new CreateSessionRequest
        {
            RequestHeader = Header(default, 1),
            ClientDescription = new ApplicationDescription
            {
                ApplicationUri = clientCertificate == null ? "urn:TOpcUa:OfficialInterop" : Program.SecureClientUri,
                ApplicationType = ApplicationType.Client
            },
            EndpointUrl = endpoint,
            SessionName = "OfficialSessionLifecycle",
            ClientNonce = ByteString.Create(nonce),
            ClientCertificate = clientCertificate == null ? default : ByteString.Create(clientCertificate.RawData),
            RequestedSessionTimeout = requestedTimeout
        }, cancellationToken);
        RequireGood(created.ResponseHeader.ServiceResult);
        if (created.AuthenticationToken.IsNull || created.SessionId.IsNull || created.RevisedSessionTimeout != requestedTimeout)
            throw new InvalidOperationException("The server returned an invalid lifecycle session identity or timeout.");
        var signature = new SignatureData();
        if (clientCertificate != null)
        {
            var pss = policyUri == SecurityPolicies.Aes256_Sha256_RsaPss;
            var algorithm = pss ? SecurityAlgorithms.RsaPssSha256 : SecurityAlgorithms.RsaSha256;
            var padding = pss ? RSASignaturePadding.Pss : RSASignaturePadding.Pkcs1;
            using var peer = serverCertificate!.AsX509Certificate2();
            using var publicKey = peer.GetRSAPublicKey()!;
            if (!created.ServerCertificate.Memory.Span.SequenceEqual(serverCertificate.RawData)
                || created.ServerNonce.Length != 32 || created.ServerSignature.Algorithm != algorithm
                || !publicKey.VerifyData(clientCertificate.RawData.Concat(nonce).ToArray(), created.ServerSignature.Signature.Memory.Span,
                    HashAlgorithmName.SHA256, padding))
                throw new InvalidOperationException("The lifecycle session server identity or application signature is invalid.");
            signature = SignChallenge(clientCertificate, created.ServerCertificate, created.ServerNonce, policyUri);
        }
        if (!activate)
        {
            return (created.AuthenticationToken, created.RevisedSessionTimeout);
        }

        var tokenPolicy = OfficialUserNames.Enabled || certificateIdentity != null
            ? created.ServerEndpoints.Memory.ToArray().First(endpoint => endpoint.SecurityPolicyUri == policyUri)
                .UserIdentityTokens.Memory.ToArray().First(policy => policy.TokenType == (certificateIdentity == null ? UserTokenType.UserName : UserTokenType.Certificate))
            : new UserTokenPolicy { PolicyId = policyId, TokenType = UserTokenType.Anonymous };
        var userSignature = new SignatureData();
        ExtensionObject userToken;
        if (certificateIdentity != null)
            (userToken, userSignature) = await OfficialCertificateUsers.EncodeAsync(certificateIdentity, tokenPolicy,
                created.ServerCertificate, created.ServerNonce, policyUri, cancellationToken);
        else
            userToken = await OfficialUserNames.EncodeAsync(tokenPolicy, serverCertificate, created.ServerNonce,
                policyUri, channel.MessageContext, cancellationToken);
        if (OfficialUserNames.Enabled)
        {
            var wrongPassword = await OfficialUserNames.EncodeAsync(tokenPolicy, serverCertificate, created.ServerNonce,
                policyUri, channel.MessageContext, cancellationToken, true);
            await RequireActivationStatusAsync(channel, created.AuthenticationToken, signature, wrongPassword,
                StatusCodes.BadUserAccessDenied, cancellationToken);
            await RequireStatusAsync(channel, created.AuthenticationToken, StatusCodes.BadSessionNotActivated, cancellationToken);
            Console.WriteLine("IdentityNegativeVerification: UserName/wrong-password; passed.");
            var malformed = await OfficialUserNames.EncodeAsync(tokenPolicy, serverCertificate, created.ServerNonce,
                policyUri, channel.MessageContext, cancellationToken);
            if (!malformed.TryGetValue<UserNameIdentityToken>(out var malformedToken))
                throw new InvalidOperationException("The official encoder did not produce a username identity token.");
            malformedToken.EncryptionAlgorithm = SecurityAlgorithms.RsaSha256;
            await RequireActivationStatusAsync(channel, created.AuthenticationToken, signature, malformed,
                StatusCodes.BadIdentityTokenInvalid, cancellationToken);
            await RequireStatusAsync(channel, created.AuthenticationToken, StatusCodes.BadSessionNotActivated, cancellationToken);
            Console.WriteLine("IdentityNegativeVerification: UserName/wrong-algorithm; passed.");
        }
        if (certificateIdentity != null)
        {
            var wrongAlgorithm = new SignatureData { Algorithm = SecurityAlgorithms.RsaSha1, Signature = userSignature.Signature };
            await RequireActivationStatusAsync(channel, created.AuthenticationToken, signature, userToken,
                StatusCodes.BadUserSignatureInvalid, cancellationToken, wrongAlgorithm);
            await RequireStatusAsync(channel, created.AuthenticationToken, StatusCodes.BadSessionNotActivated, cancellationToken);
            Console.WriteLine("IdentityNegativeVerification: Certificate/wrong-algorithm; passed.");
            var corrupted = userSignature.Signature.Memory.ToArray();
            corrupted[0] ^= 1;
            await RequireActivationStatusAsync(channel, created.AuthenticationToken, signature, userToken,
                StatusCodes.BadUserSignatureInvalid, cancellationToken,
                new SignatureData { Algorithm = userSignature.Algorithm, Signature = ByteString.Create(corrupted) });
            await RequireStatusAsync(channel, created.AuthenticationToken, StatusCodes.BadSessionNotActivated, cancellationToken);
            Console.WriteLine("IdentityNegativeVerification: Certificate/wrong-signature; passed.");
        }
        var activated = (ActivateSessionResponse)await channel.SendRequestAsync(new ActivateSessionRequest
        {
            RequestHeader = Header(created.AuthenticationToken, 2),
            ClientSignature = signature,
            UserIdentityToken = userToken,
            UserTokenSignature = userSignature
        }, cancellationToken);
        RequireGood(activated.ResponseHeader.ServiceResult);
        if (OfficialUserNames.Enabled && clientCertificate != null)
        {
            if (activated.ServerNonce.IsEmpty || activated.ServerNonce.Memory.Span.SequenceEqual(created.ServerNonce.Memory.Span))
                throw new InvalidOperationException("A successful username activation did not replace the server challenge.");
            await RequireActivationStatusAsync(channel, created.AuthenticationToken,
                SignChallenge(clientCertificate!, created.ServerCertificate, activated.ServerNonce, policyUri), userToken,
                StatusCodes.BadIdentityTokenInvalid, cancellationToken);
            await ReadValueAsync(channel, created.AuthenticationToken, cancellationToken);
            Console.WriteLine("IdentityNegativeVerification: UserName/replayed-secret; passed.");
        }
        if (certificateIdentity != null)
        {
            if (activated.ServerNonce.IsEmpty || activated.ServerNonce.Memory.Span.SequenceEqual(created.ServerNonce.Memory.Span))
                throw new InvalidOperationException("A certificate activation did not replace the server challenge.");
            await RequireActivationStatusAsync(channel, created.AuthenticationToken,
                SignChallenge(clientCertificate!, created.ServerCertificate, activated.ServerNonce, policyUri), userToken,
                StatusCodes.BadUserSignatureInvalid, cancellationToken, userSignature);
            await ReadValueAsync(channel, created.AuthenticationToken, cancellationToken);
            Console.WriteLine("IdentityNegativeVerification: Certificate/replayed-signature; passed.");
        }
        return (created.AuthenticationToken, created.RevisedSessionTimeout);
    }

    /// <summary>
    /// 应用签名始终使用当前服务器挑战，重放测试只保留旧密码封装而不能被旧应用签名提前拒绝。
    /// </summary>
    private static SignatureData SignChallenge(OfficialCertificate clientCertificate, ByteString certificate, ByteString nonce, string policyUri)
    {
        using var local = clientCertificate.AsX509Certificate2();
        using var key = local.GetRSAPrivateKey()!;
        var pss = policyUri == SecurityPolicies.Aes256_Sha256_RsaPss;
        return new SignatureData
        {
            Algorithm = pss ? SecurityAlgorithms.RsaPssSha256 : SecurityAlgorithms.RsaSha256,
            Signature = ByteString.Create(key.SignData(certificate.Memory.ToArray().Concat(nonce.Memory.ToArray()).ToArray(),
                HashAlgorithmName.SHA256, pss ? RSASignaturePadding.Pss : RSASignaturePadding.Pkcs1))
        };
    }

    /// <summary>
    /// 精确检查激活拒绝的服务状态，官方异常与显式 ServiceFault 使用相同断言，成功不能被吞为拒绝。
    /// </summary>
    private static async Task RequireActivationStatusAsync(ITransportChannel channel, NodeId token, SignatureData signature,
        ExtensionObject userToken, StatusCode expected, CancellationToken cancellationToken, SignatureData? userSignature = null)
    {
        StatusCode actual;
        try
        {
            var response = await channel.SendRequestAsync(new ActivateSessionRequest
            {
                RequestHeader = Header(token, 20),
                ClientSignature = signature,
                UserIdentityToken = userToken,
                UserTokenSignature = userSignature ?? new SignatureData()
            }, cancellationToken);
            actual = response.ResponseHeader.ServiceResult;
        }
        catch (ServiceResultException exception)
        {
            actual = exception.StatusCode;
        }
        if (actual != expected)
            throw new InvalidOperationException($"The session activation status was {actual}, expected {expected}.");
    }

    /// <summary>
    /// 官方解码后的 Double 必须等于前一会话真实写入的值，会话重建不回滚或重置业务数据。
    /// </summary>
    private static async Task ReadValueAsync(ITransportChannel channel, NodeId token, CancellationToken cancellationToken)
    {
        var read = (ReadResponse)await channel.SendRequestAsync(Read(token), cancellationToken);
        RequireGood(read.ResponseHeader.ServiceResult);
        if (read.Results.Count != 1 || read.Results[0].StatusCode != StatusCodes.Good || read.Results[0].WrappedValue.GetDouble() != 44.5)
            throw new InvalidOperationException("The recreated session did not preserve the independently written Double value.");
    }

    /// <summary>
    /// 标准通道可能返回 ServiceFault 或抛出官方服务异常，两种结果都必须包含相同精确状态。
    /// </summary>
    private static async Task RequireStatusAsync(ITransportChannel channel, NodeId token, StatusCode expected, CancellationToken cancellationToken)
    {
        StatusCode actual;
        try
        {
            var response = await channel.SendRequestAsync(Read(token), cancellationToken);
            actual = response.ResponseHeader.ServiceResult;
        }
        catch (ServiceResultException exception)
        {
            actual = exception.StatusCode;
        }
        if (actual != expected)
            throw new InvalidOperationException($"The session lifecycle status was {actual}, expected {expected}.");
    }

    /// <summary>
    /// 每个请求保留独立头和业务节点，完成后的句柄可以复用，不与通道线请求编号混用。
    /// </summary>
    private static ReadRequest Read(NodeId token)
    {
        return new ReadRequest
        {
            RequestHeader = Header(token, 3),
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { new ReadValueId { NodeId = new NodeId("Setpoint", 1), AttributeId = Attributes.Value } }
        };
    }

    /// <summary>
    /// 认证、服务句柄和期限均由官方客户端独占，不借用新库的请求头或时钟实现。
    /// </summary>
    private static RequestHeader Header(NodeId token, uint handle)
    {
        return new RequestHeader { AuthenticationToken = token, RequestHandle = handle, Timestamp = DateTimeUtc.Now, TimeoutHint = 10000 };
    }

    /// <summary>
    /// 必须取得 Good，Uncertain 或 Bad 都不能作为生命周期成功。
    /// </summary>
    private static void RequireGood(StatusCode status)
    {
        if (status != StatusCodes.Good)
            throw new ServiceResultException(status);
    }
}
