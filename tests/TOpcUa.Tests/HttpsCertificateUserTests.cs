using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>独立证书用户按None端点合同签名，固定服务器身份、挑战和用户授权，真实服务拒绝不能污染原会话。</summary>
public sealed class HttpsCertificateUserTests
{
    /// <summary>十九条经典和增强策略分别保留身份，服务器始终为独立RSA应用证书。</summary>
    public static IEnumerable<TestCaseData> Policies
    {
        get
        {
            foreach (var policy in new[] { UaSecurityPolicies.Basic128Rsa15, UaSecurityPolicies.Basic256, UaSecurityPolicies.Basic256Sha256,
                UaSecurityPolicies.Aes128_Sha256_RsaOaep, UaSecurityPolicies.Aes256_Sha256_RsaPss,
                UaSecurityPolicies.ECC_nistP256, UaSecurityPolicies.ECC_nistP384, UaSecurityPolicies.ECC_brainpoolP256r1, UaSecurityPolicies.ECC_brainpoolP384r1,
                UaSecurityPolicies.RSA_DH_AesGcm, UaSecurityPolicies.RSA_DH_ChaChaPoly,
                UaSecurityPolicies.ECC_nistP256_AesGcm, UaSecurityPolicies.ECC_nistP256_ChaChaPoly,
                UaSecurityPolicies.ECC_nistP384_AesGcm, UaSecurityPolicies.ECC_nistP384_ChaChaPoly,
                UaSecurityPolicies.ECC_brainpoolP256r1_AesGcm, UaSecurityPolicies.ECC_brainpoolP256r1_ChaChaPoly,
                UaSecurityPolicies.ECC_brainpoolP384r1_AesGcm, UaSecurityPolicies.ECC_brainpoolP384r1_ChaChaPoly })
                yield return new TestCaseData(policy).SetName("HttpsCertificateUser_" + policy[(policy.LastIndexOf('#') + 1)..]);
        }
    }

    /// <summary>None广告及内容头不变，无客户端应用证书仍完成并发再激活、原会话读写、关闭及旧句柄拒绝。</summary>
    [TestCaseSource(nameof(Policies))]
    public async Task IndependentPoliciesCompleteOriginalSessionWithoutAnApplicationIdentity(string policy)
    {
        await using var fixture = new HttpsCertificateUserFixture(policy);
        await fixture.StartAsync();
        Assert.That(fixture.Server.Transport.RequiresClientCertificate, Is.False);
        byte[]? clientNonce = null; byte[]? serverNonce = null;
        var proofCount = 0;
        var probe = new HttpsSessionProbe(fixture.Server)
        {
            Before = (request, _) =>
            {
                if (request is CreateSessionRequest creating) clientNonce = creating.ClientNonce!.ToArray();
                if (request is ActivateSessionRequest activating)
                {
                    Assert.That(Verify(fixture.User, activating.UserTokenSignature,
                        Proof(fixture, clientNonce!, serverNonce!), policy), Is.True);
                    proofCount++;
                }
                return Task.CompletedTask;
            },
            Rewrite = (_, response) =>
            {
                if (response is CreateSessionResponse creating) serverNonce = creating.ServerNonce!.ToArray();
                if (response is ActivateSessionResponse activating) serverNonce = activating.ServerNonce!.ToArray();
                return response;
            }
        };
        using var http = new HttpsTestClient(new HttpsBinaryHandler(async (message, token) =>
        {
            Assert.That(message.Content!.Headers.Contains(UaHttpsServerTransport.SecurityPolicyHeader), Is.False);
            return await probe.SendAsync(message, token);
        }));
        await using var client = new UaHttpsClient(HttpsCertificateUserFixture.Endpoint, http, fixture.Options());
        var endpoint = (await client.GetEndpointsAsync(new(), fixture.Server.Budget.Token)).Endpoints!.Single();
        Assert.That(endpoint.SecurityMode, Is.EqualTo(MessageSecurityMode.None)); Assert.That(endpoint.SecurityPolicyUri, Is.EqualTo(UaSecurityPolicies.None));
        Assert.That(endpoint.UserIdentityTokens!.Single(item => item.TokenType == UserTokenType.Certificate).SecurityPolicyUri, Is.EqualTo(policy));
        await client.OpenSessionAsync(fixture.Server.Budget.Token);
        var original = client.AuthenticationToken; var session = client.SessionId; var captured = client.CaptureSession();
        await Task.WhenAll(client.ReactivateSessionAsync(fixture.Server.Budget.Token).AsTask(), client.ReactivateSessionAsync(fixture.Server.Budget.Token).AsTask());
        Assert.That(client.AuthenticationToken, Is.EqualTo(original)); Assert.That(client.SessionId, Is.EqualTo(session));
        Assert.That(fixture.UserCalls, Is.EqualTo(3)); Assert.That(proofCount, Is.EqualTo(3));
        Assert.That(probe.Requests.OfType<CreateSessionRequest>().Single().ClientCertificate, Is.Null.Or.Empty);
        Assert.That(probe.Requests.OfType<ActivateSessionRequest>().All(item => item.ClientSignature.Signature is not { Length: > 0 }), Is.True);
        Assert.That((await client.WriteAsync(new()
        {
            NodesToWrite = new[] { new WriteValue { NodeId = HttpsServerFixture.ValueId,
            AttributeId = UaAttributeIds.Value, Value = new(UaVariant.FromInt32(83)) } }
        }, fixture.Server.Budget.Token)).Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Assert.That(HttpsClientTests.Value(await captured.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Server.Budget.Token)), Is.EqualTo(83));
        await client.CloseSessionAsync(fixture.Server.Budget.Token);
        Assert.That((await Assert.ThrowsAsync<UaException>(async () => await captured.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Server.Budget.Token)))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadSessionClosed));
    }

    /// <summary>BCL独立重建首叶/增强摘要输入，错误整链或角色输入和旧挑战均拒绝，修正及后继便利激活保持原Token。</summary>
    [TestCase(UaSecurityPolicies.Basic256Sha256)]
    [TestCase(UaSecurityPolicies.RSA_DH_AesGcm)]
    [TestCase(UaSecurityPolicies.ECC_nistP384_AesGcm)]
    public async Task IndependentBclProofRejectsWrongInputsWithoutConsumingTheChallenge(string policy)
    {
        await using var fixture = new HttpsCertificateUserFixture(policy);
        await fixture.StartAsync();
        byte[]? clientNonce = null; byte[]? serverNonce = null;
        var proofCount = 0;
        var probe = new HttpsSessionProbe(fixture.Server)
        {
            Before = (request, _) =>
            {
                if (request is CreateSessionRequest creating) clientNonce = creating.ClientNonce!.ToArray();
                if (request is ActivateSessionRequest activating)
                {
                    Assert.That(Verify(fixture.User, activating.UserTokenSignature,
                        Proof(fixture, clientNonce!, serverNonce!), policy), Is.True);
                    proofCount++;
                }
                return Task.CompletedTask;
            },
            Rewrite = (_, response) =>
            {
                if (response is CreateSessionResponse creating) serverNonce = creating.ServerNonce!.ToArray();
                if (response is ActivateSessionResponse activating) serverNonce = activating.ServerNonce!.ToArray();
                return response;
            }
        };
        using var http = new HttpsTestClient(new HttpsBinaryHandler(probe.SendAsync));
        await using var client = new UaHttpsClient(HttpsCertificateUserFixture.Endpoint, http, fixture.Options());
        await client.OpenSessionAsync(fixture.Server.Budget.Token);
        var original = client.AuthenticationToken;
        probe.Before = null;
        var data = Proof(fixture, clientNonce!, serverNonce!);
        var request = new ActivateSessionRequest
        {
            UserIdentityToken = UaMessageEncoding.EncodeExtension(new X509IdentityToken
            { PolicyId = "certificate", CertificateData = fixture.User.RawData }),
            UserTokenSignature = Sign(fixture.User,
                CertificateFixture.EncodeChain(fixture.Pki.ServerCertificate, fixture.Pki.Certificates.Issuer).Concat(serverNonce!).ToArray(), policy)
        };
        var wrong = await Assert.ThrowsAsync<UaException>(async () => await client.ActivateSessionAsync(request, fixture.Server.Budget.Token));
        Assert.That(wrong!.StatusCode, Is.EqualTo(UaStatusCodes.BadUserSignatureInvalid)); Assert.That(fixture.UserCalls, Is.EqualTo(1));
        request.UserTokenSignature = Sign(fixture.User, data, policy);
        await client.ActivateSessionAsync(request, fixture.Server.Budget.Token);
        var reused = await Assert.ThrowsAsync<UaException>(async () => await client.ActivateSessionAsync(request, fixture.Server.Budget.Token));
        Assert.That(reused!.StatusCode, Is.EqualTo(UaStatusCodes.BadUserSignatureInvalid)); Assert.That(fixture.UserCalls, Is.EqualTo(2));
        await client.ReactivateSessionAsync(fixture.Server.Budget.Token);
        Assert.That(client.AuthenticationToken, Is.EqualTo(original)); Assert.That(fixture.UserCalls, Is.EqualTo(3)); Assert.That(proofCount, Is.EqualTo(1));
        Assert.That(HttpsClientTests.Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Server.Budget.Token)), Is.EqualTo(10));
    }

    /// <summary>账户拒绝不替换原认证或挑战，恢复授权后可重试同一会话且不再创建。</summary>
    [Test]
    public async Task AccountRejectionPreservesTheOriginalSessionAndChallenge()
    {
        await using var fixture = new HttpsCertificateUserFixture(UaSecurityPolicies.ECC_nistP384_AesGcm);
        await fixture.StartAsync();
        var probe = new HttpsSessionProbe(fixture.Server);
        using var http = new HttpsTestClient(new HttpsBinaryHandler(probe.SendAsync));
        await using var client = new UaHttpsClient(HttpsCertificateUserFixture.Endpoint, http, fixture.Options());
        await client.OpenSessionAsync(fixture.Server.Budget.Token);
        var original = client.AuthenticationToken;
        fixture.AcceptUser = false;
        var refused = await Assert.ThrowsAsync<UaException>(async () => await client.ReactivateSessionAsync(fixture.Server.Budget.Token));
        Assert.That(refused!.StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied)); Assert.That(client.AuthenticationToken, Is.EqualTo(original));
        fixture.AcceptUser = true;
        await client.ReactivateSessionAsync(fixture.Server.Budget.Token);
        Assert.That(fixture.UserCalls, Is.EqualTo(3)); Assert.That(probe.Requests.OfType<CreateSessionRequest>().Count(), Is.EqualTo(1));
        Assert.That(HttpsClientTests.Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Server.Budget.Token)), Is.EqualTo(10));
    }

    /// <summary>发现的用户策略、服务器身份或None模式损坏时不发送Create或用户身份，恢复后同客户端可用。</summary>
    [TestCase("user-policy")]
    [TestCase("empty-user-policy")]
    [TestCase("server-certificate")]
    [TestCase("server-uri")]
    [TestCase("mode")]
    public async Task InvalidDiscoveryCannotSendCredentialsAndCanRecover(string invalid)
    {
        await using var fixture = new HttpsCertificateUserFixture(UaSecurityPolicies.RSA_DH_AesGcm);
        await fixture.StartAsync();
        var probe = new HttpsSessionProbe(fixture.Server)
        {
            Rewrite = (_, response) =>
        {
            if (response is not GetEndpointsResponse discovery) return response;
            var endpoint = discovery.Endpoints!.Single();
            if (invalid == "user-policy") endpoint.UserIdentityTokens!.Single(item => item.TokenType == UserTokenType.Certificate).SecurityPolicyUri = UaSecurityPolicies.None;
            if (invalid == "empty-user-policy") endpoint.UserIdentityTokens!.Single(item => item.TokenType == UserTokenType.Certificate).SecurityPolicyUri = null;
            if (invalid == "server-certificate") endpoint.ServerCertificate = fixture.Pki.ClientCertificate.RawData;
            if (invalid == "server-uri") endpoint.Server.ApplicationUri = SecurityHandshakeFixture.ClientUri;
            if (invalid == "mode") endpoint.SecurityMode = MessageSecurityMode.SignAndEncrypt;
            return new GetEndpointsResponse { ResponseHeader = discovery.ResponseHeader, Endpoints = discovery.Endpoints };
        }
        };
        using var http = new HttpsTestClient(new HttpsBinaryHandler(probe.SendAsync));
        await using var client = new UaHttpsClient(HttpsCertificateUserFixture.Endpoint, http, fixture.Options());
        var rejected = await Assert.ThrowsAsync<UaException>(async () => await client.OpenSessionAsync(fixture.Server.Budget.Token));
        Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecurityPolicyRejected));
        Assert.That(probe.Requests.OfType<CreateSessionRequest>(), Is.Empty); Assert.That(probe.Requests.OfType<ActivateSessionRequest>(), Is.Empty);
        probe.Rewrite = null;
        await client.OpenSessionAsync(fixture.Server.Budget.Token);
        Assert.That(fixture.UserCalls, Is.EqualTo(1));
    }

    /// <summary>None端点的经典用户签名输入使用服务器首叶；增强输入由独立BCL摘要构建，不使用产品拼接器。</summary>
    internal static byte[] Proof(HttpsCertificateUserFixture fixture, byte[] clientNonce, byte[] serverNonce)
    {
        var leaf = fixture.Pki.ServerCertificate.RawData;
        if (!fixture.Policy.AuthenticatedEncryption) return leaf.Concat(serverNonce).ToArray();
        var digest = fixture.Policy.SignatureHash == HashAlgorithmName.SHA384 ? SHA384.HashData(leaf) : SHA256.HashData(leaf);
        return serverNonce.Concat(digest).Concat(clientNonce).ToArray();
    }

    /// <summary>BCL直接签用户证明，算法身份来自生成常量，预期正文不经过产品会话拼接器。</summary>
    internal static SignatureData Sign(X509Certificate2 certificate, byte[] data, string policy)
    {
        using var rsa = certificate.GetRSAPrivateKey();
        if (rsa != null) return new()
        {
            Algorithm = UaSecurityPolicy.Resolve(policy).SignatureUri,
            Signature = rsa.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
        };
        using var ecc = certificate.GetECDsaPrivateKey();
        return new() { Signature = ecc!.SignData(data, HashAlgorithmName.SHA384, DSASignatureFormat.IeeeP1363FixedFieldConcatenation) };
    }

    /// <summary>BCL独立验证线上用户签名，不能把双端一致的错误公式当成协议正确。</summary>
    private static bool Verify(X509Certificate2 certificate, SignatureData signature, byte[] data, string policy)
    {
        var plan = UaSecurityPolicy.Resolve(policy);
        using var rsa = certificate.GetRSAPublicKey();
        Assert.That(signature.Algorithm, Is.EqualTo(rsa != null ? plan.SignatureUri : null));
        if (rsa != null) return rsa.VerifyData(data, signature.Signature!, plan.SignatureHash,
            policy == UaSecurityPolicies.Aes256_Sha256_RsaPss ? RSASignaturePadding.Pss : RSASignaturePadding.Pkcs1);
        using var ecc = certificate.GetECDsaPublicKey();
        return ecc!.VerifyData(data, signature.Signature!, plan.SignatureHash, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }
}
