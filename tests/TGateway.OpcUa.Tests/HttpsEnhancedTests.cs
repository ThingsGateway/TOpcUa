using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>增强HTTPS证明独立TLS/应用叶及最新挑战的实际服务行为，并以BCL独立重建三个角色的签名输入。</summary>
public sealed class HttpsEnhancedTests
{
    /// <summary>全部八条ECC AEAD和两条RSA-DH策略保留真实平台身份，不把不支持算法算作握手成功。</summary>
    public static IEnumerable<TestCaseData> Identities
    {
        get
        {
            foreach (var policy in new[] { UaSecurityPolicies.ECC_nistP256_AesGcm, UaSecurityPolicies.ECC_nistP256_ChaChaPoly,
                UaSecurityPolicies.ECC_nistP384_AesGcm, UaSecurityPolicies.ECC_nistP384_ChaChaPoly,
                UaSecurityPolicies.ECC_brainpoolP256r1_AesGcm, UaSecurityPolicies.ECC_brainpoolP256r1_ChaChaPoly,
                UaSecurityPolicies.ECC_brainpoolP384r1_AesGcm, UaSecurityPolicies.ECC_brainpoolP384r1_ChaChaPoly,
                UaSecurityPolicies.RSA_DH_AesGcm, UaSecurityPolicies.RSA_DH_ChaChaPoly })
                foreach (var identity in new[] { UserTokenType.Anonymous, UserTokenType.UserName, UserTokenType.Certificate })
                    yield return new TestCaseData(policy, identity).SetName("HttpsEnhanced_" + policy[(policy.LastIndexOf('#') + 1)..] + "_" + identity
                        + (UaSecurityPolicy.Resolve(policy).IsSupported ? string.Empty : "_PlatformRejection"));
        }
    }

    /// <summary>两端TLS叶、两端应用叶和用户叶各自独立，真实创建/连续再激活/读写/关闭共用原Session与Token。</summary>
    [TestCaseSource(nameof(Identities))]
    public async Task DistinctChannelAndApplicationLeavesCompleteOriginalSessionTraffic(string policy, UserTokenType identity)
    {
        await using var fixture = new HttpsEnhancedFixture(policy);
        using var http = fixture.Server.CreateClient();
        if (!fixture.Policy.IsSupported)
        {
            var unsupported = Assert.Throws<UaException>(() => new UaHttpsClient(HttpsEnhancedFixture.Endpoint, http, fixture.Options(identity)));
            Assert.That(unsupported!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecurityPolicyRejected));
            return;
        }
        await fixture.StartAsync();
        Assert.That(fixture.ValidateTls(), Is.True);
        await using var client = new UaHttpsClient(HttpsEnhancedFixture.Endpoint, http, fixture.Options(identity));
        await client.OpenSessionAsync(fixture.Server.Budget.Token);
        var original = client.AuthenticationToken; var sessionId = client.SessionId; var captured = client.CaptureSession();
        await client.ReactivateSessionAsync(fixture.Server.Budget.Token);
        await client.ReactivateSessionAsync(fixture.Server.Budget.Token);
        Assert.That(client.AuthenticationToken, Is.EqualTo(original)); Assert.That(client.SessionId, Is.EqualTo(sessionId));
        Assert.That(HttpsClientTests.Value(await captured.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Server.Budget.Token)), Is.EqualTo(10));
        Assert.That((await captured.WriteAsync(new() { NodesToWrite = new[] { new WriteValue { NodeId = HttpsServerFixture.ValueId,
            AttributeId = UaAttributeIds.Value, Value = new(UaVariant.FromInt32(61)) } } }, fixture.Server.Budget.Token)).Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Assert.That(HttpsClientTests.Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Server.Budget.Token)), Is.EqualTo(61));
        await client.CloseSessionAsync(fixture.Server.Budget.Token);
        Assert.That((await Assert.ThrowsAsync<UaException>(async () => await captured.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Server.Budget.Token)))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadSessionClosed));
    }

    /// <summary>BCL按官方字节顺序单独验服务、应用及用户证明，SHA256/SHA384不借用产品签名拼接器作为预期。</summary>
    [TestCase(UaSecurityPolicies.RSA_DH_AesGcm, TestName = "HttpsEnhanced_IndependentRsaProofs")]
    [TestCase(UaSecurityPolicies.ECC_nistP384_AesGcm, TestName = "HttpsEnhanced_IndependentP384Proofs")]
    public async Task IndependentBclVerifiesAllThreeRoleProofs(string policy)
    {
        await using var fixture = new HttpsEnhancedFixture(policy);
        await fixture.StartAsync(); fixture.ValidateTls();
        byte[]? clientNonce = null; byte[]? serverNonce = null; byte[]? clientChain = null; byte[]? serverChain = null;
        var serverProofs = 0; var applicationProofs = 0; var userProofs = 0;
        var probe = new HttpsSessionProbe(fixture.Server)
        {
            Before = (request, _) =>
            {
                if (request is CreateSessionRequest create) { clientNonce = create.ClientNonce!.ToArray(); clientChain = create.ClientCertificate!.ToArray(); }
                if (request is ActivateSessionRequest activate)
                {
                    var data = SignatureInput(fixture, false, false, clientNonce!, serverNonce!);
                    Assert.That(Verify(fixture.ClientApplication, activate.ClientSignature, data), Is.True); applicationProofs++;
                    var userData = SignatureInput(fixture, false, true, clientNonce!, serverNonce!);
                    Assert.That(Verify(fixture.UserCertificate, activate.UserTokenSignature, userData), Is.True); userProofs++;
                    Assert.That(Verify(fixture.ClientApplication, activate.ClientSignature, userData), Is.False);
                }
                return Task.CompletedTask;
            },
            Rewrite = (_, response) =>
            {
                if (response is CreateSessionResponse create)
                {
                    serverNonce = create.ServerNonce!.ToArray(); serverChain = create.ServerCertificate!.ToArray();
                    Assert.That(Verify(fixture.ServerApplication, create.ServerSignature,
                        SignatureInput(fixture, true, false, clientNonce!, serverNonce)), Is.True); serverProofs++;
                    Assert.That(clientChain, Is.Not.EqualTo(fixture.TlsClient.RawData)); Assert.That(serverChain, Is.Not.EqualTo(fixture.TlsServer.RawData));
                }
                if (response is ActivateSessionResponse activate) serverNonce = activate.ServerNonce!.ToArray();
                return response;
            }
        };
        using var http = new HttpClient(new HttpsBinaryHandler(probe.SendAsync));
        await using var client = new UaHttpsClient(HttpsEnhancedFixture.Endpoint, http, fixture.Options(UserTokenType.Certificate));
        await client.OpenSessionAsync(fixture.Server.Budget.Token);
        await client.ReactivateSessionAsync(fixture.Server.Budget.Token);
        Assert.That(serverProofs, Is.EqualTo(1)); Assert.That(applicationProofs, Is.EqualTo(2)); Assert.That(userProofs, Is.EqualTo(2));
        Assert.That(HttpsClientTests.Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Server.Budget.Token)), Is.EqualTo(10));
    }

    /// <summary>未观察成功TLS回调时只能发现，不发送Create或任何身份；BCL链/主机错误或错误叶也不能授予绑定，正确回调后可恢复。</summary>
    [TestCase(SslPolicyErrors.None, TestName = "HttpsEnhanced_MissingTlsCallback")]
    [TestCase(SslPolicyErrors.RemoteCertificateChainErrors, TestName = "HttpsEnhanced_ChainErrorCannotBind")]
    [TestCase(SslPolicyErrors.RemoteCertificateNameMismatch, TestName = "HttpsEnhanced_NameErrorCannotBind")]
    [TestCase(SslPolicyErrors.RemoteCertificateNotAvailable, TestName = "HttpsEnhanced_MissingCertificateCannotBind")]
    public async Task UnvalidatedTlsCannotSendSessionCredentialsAndCanRecover(SslPolicyErrors errors)
    {
        await using var fixture = new HttpsEnhancedFixture(UaSecurityPolicies.ECC_nistP256_AesGcm);
        await fixture.StartAsync();
        Assert.That(fixture.ValidateTls(fixture.ServerApplication), Is.False);
        if (errors != SslPolicyErrors.None) Assert.That(fixture.ValidateTls(errors: errors), Is.False);
        var probe = new HttpsSessionProbe(fixture.Server);
        using var http = new HttpClient(new HttpsBinaryHandler(probe.SendAsync));
        await using var client = new UaHttpsClient(HttpsEnhancedFixture.Endpoint, http, fixture.Options(UserTokenType.UserName));
        var rejected = await Assert.ThrowsAsync<UaException>(async () => await client.OpenSessionAsync(fixture.Server.Budget.Token));
        Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecurityChecksFailed));
        Assert.That(probe.Requests.OfType<CreateSessionRequest>(), Is.Empty); Assert.That(probe.Requests.OfType<ActivateSessionRequest>(), Is.Empty);
        Assert.That(fixture.ValidateTls(), Is.True);
        await client.OpenSessionAsync(fixture.Server.Budget.Token);
        Assert.That(HttpsClientTests.Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Server.Budget.Token)), Is.EqualTo(10));
    }

    /// <summary>服务器错误TLS叶破坏应用证明，已知Token会被清理而不公布身份；固定选项的外部缓冲修改不能改变正确绑定。</summary>
    [TestCase(false, TestName = "HttpsEnhanced_WrongServerTlsLeaf")]
    [TestCase(true, TestName = "HttpsEnhanced_OwnedServerTlsLeaf")]
    public async Task ServerTlsLeafMustMatchAndOwnItsConfiguredBytes(bool owned)
    {
        await using var fixture = new HttpsEnhancedFixture(UaSecurityPolicies.ECC_nistP256_AesGcm);
        var bytes = (owned ? fixture.TlsServer : fixture.ServerApplication).RawDataMemory.ToArray();
        await fixture.StartAsync(bytes);
        bytes.AsSpan().Fill(byte.MaxValue);
        fixture.ValidateTls();
        var probe = new HttpsSessionProbe(fixture.Server);
        using var http = new HttpClient(new HttpsBinaryHandler(probe.SendAsync));
        await using var client = new UaHttpsClient(HttpsEnhancedFixture.Endpoint, http, fixture.Options());
        if (!owned)
        {
            var error = await Assert.ThrowsAsync<UaException>(async () => await client.OpenSessionAsync(fixture.Server.Budget.Token));
            Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadApplicationSignatureInvalid));
            Assert.That(client.AuthenticationToken.IsNull, Is.True); Assert.That(probe.Requests.OfType<ActivateSessionRequest>(), Is.Empty);
            Assert.That(probe.Requests.OfType<CloseSessionRequest>().Count(), Is.EqualTo(1));
            return;
        }
        await client.OpenSessionAsync(fixture.Server.Budget.Token);
        await client.ReactivateSessionAsync(fixture.Server.Budget.Token);
        Assert.That(HttpsClientTests.Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Server.Budget.Token)), Is.EqualTo(10));
    }

    /// <summary>真实客户端TLS叶与UA应用叶不同仍可认证，换用应用叶盗取Token必须被拒绝，原TLS连接继续正常。</summary>
    [Test]
    public async Task TokenRemainsBoundToTheOriginalTlsLeafAcrossDifferentApplicationIdentity()
    {
        await using var fixture = new HttpsEnhancedFixture(UaSecurityPolicies.ECC_nistP256_AesGcm);
        await fixture.StartAsync(); fixture.ValidateTls();
        using var http = fixture.Server.CreateClient();
        await using var client = new UaHttpsClient(HttpsEnhancedFixture.Endpoint, http, fixture.Options());
        await client.OpenSessionAsync(fixture.Server.Budget.Token);
        var original = client.AuthenticationToken;
        fixture.Server.TlsClientCertificate = fixture.ClientApplication;
        var error = await Assert.ThrowsAsync<UaException>(async () => await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Server.Budget.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadCertificateInvalid)); Assert.That(client.AuthenticationToken, Is.EqualTo(original));
        fixture.Server.TlsClientCertificate = fixture.TlsClient;
        await client.ReactivateSessionAsync(fixture.Server.Budget.Token);
        Assert.That(HttpsClientTests.Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Server.Budget.Token)), Is.EqualTo(10));
    }

    /// <summary>客户端误把应用叶当成TLS客户端叶会破坏服务端证明，在发送用户身份前拒绝并清理；正确双叶后继可恢复。</summary>
    [Test]
    public async Task IncorrectClientTlsBindingCannotSendIdentityAndCleanupAllowsTheCorrectBinding()
    {
        await using var fixture = new HttpsEnhancedFixture(UaSecurityPolicies.ECC_nistP256_AesGcm);
        await fixture.StartAsync();
        var wrong = new UaHttpsTlsBinding(HttpsEnhancedFixture.Endpoint, fixture.TlsServer, fixture.ClientApplication);
        using var callback = new HttpRequestMessage(HttpMethod.Post, HttpsEnhancedFixture.Endpoint);
        Assert.That(wrong.ValidateServerCertificate(callback, fixture.TlsServer, null, SslPolicyErrors.None), Is.True);
        var probe = new HttpsSessionProbe(fixture.Server);
        using var http = new HttpClient(new HttpsBinaryHandler(probe.SendAsync));
        await using (var client = new UaHttpsClient(HttpsEnhancedFixture.Endpoint, http, fixture.Options(UserTokenType.UserName) with { TlsBinding = wrong }))
        {
            var error = await Assert.ThrowsAsync<UaException>(async () => await client.OpenSessionAsync(fixture.Server.Budget.Token));
            Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadApplicationSignatureInvalid));
            Assert.That(client.AuthenticationToken.IsNull, Is.True);
            Assert.That(probe.Requests.OfType<ActivateSessionRequest>(), Is.Empty); Assert.That(probe.Requests.OfType<CloseSessionRequest>().Count(), Is.EqualTo(1));
        }
        fixture.ValidateTls();
        await using var correct = new UaHttpsClient(HttpsEnhancedFixture.Endpoint, http, fixture.Options(UserTokenType.UserName));
        await correct.OpenSessionAsync(fixture.Server.Budget.Token);
        Assert.That(HttpsClientTests.Value(await correct.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Server.Budget.Token)), Is.EqualTo(10));
    }

    /// <summary>独立用户证书不能签应用证明代替增强用户证明；拒绝保留原挑战，正确同挑战成功后便利入口继续使用最新挑战。</summary>
    [TestCase(UaSecurityPolicies.RSA_DH_AesGcm, TestName = "HttpsEnhanced_RsaRejectsApplicationAsUserProof")]
    [TestCase(UaSecurityPolicies.ECC_nistP384_AesGcm, TestName = "HttpsEnhanced_P384RejectsApplicationAsUserProof")]
    public async Task IndependentUserProofCannotBeReplacedByTheApplicationSignatureInput(string policy)
    {
        await using var fixture = new HttpsEnhancedFixture(policy);
        await fixture.StartAsync(); fixture.ValidateTls();
        byte[]? clientNonce = null; byte[]? serverNonce = null;
        var probe = new HttpsSessionProbe(fixture.Server)
        {
            Before = (request, _) => { if (request is CreateSessionRequest create) clientNonce = create.ClientNonce!.ToArray(); return Task.CompletedTask; },
            Rewrite = (_, response) => { if (response is ActivateSessionResponse activate) serverNonce = activate.ServerNonce!.ToArray(); return response; }
        };
        using var http = new HttpClient(new HttpsBinaryHandler(probe.SendAsync));
        await using var client = new UaHttpsClient(HttpsEnhancedFixture.Endpoint, http, fixture.Options(UserTokenType.Certificate));
        await client.OpenSessionAsync(fixture.Server.Budget.Token);
        var original = client.AuthenticationToken;
        var applicationData = SignatureInput(fixture, false, false, clientNonce!, serverNonce!);
        var request = new ActivateSessionRequest
        {
            ClientSignature = Sign(fixture.ClientApplication, applicationData),
            UserTokenSignature = Sign(fixture.UserCertificate, applicationData),
            UserIdentityToken = UaMessageEncoding.EncodeExtension(new X509IdentityToken { PolicyId = "certificate", CertificateData = fixture.UserCertificate.RawData })
        };
        var error = await Assert.ThrowsAsync<UaException>(async () => await client.ActivateSessionAsync(request, fixture.Server.Budget.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadUserSignatureInvalid)); Assert.That(client.AuthenticationToken, Is.EqualTo(original));
        Assert.That(HttpsClientTests.Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Server.Budget.Token)), Is.EqualTo(10));
        request.UserTokenSignature = Sign(fixture.UserCertificate, SignatureInput(fixture, false, true, clientNonce!, serverNonce!));
        await client.ActivateSessionAsync(request, fixture.Server.Budget.Token);
        await client.ReactivateSessionAsync(fixture.Server.Budget.Token);
        Assert.That(client.AuthenticationToken, Is.EqualTo(original));
        Assert.That(HttpsClientTests.Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Server.Budget.Token)), Is.EqualTo(10));
    }

    /// <summary>固定TLS回调不能被同主机其它路径、其它主机或未知来源借用，合法回调后固定客户端仍可实际创建。</summary>
    [TestCase("path", TestName = "HttpsEnhanced_CallbackWrongPath")]
    [TestCase("host", TestName = "HttpsEnhanced_CallbackWrongHost")]
    [TestCase("sender", TestName = "HttpsEnhanced_CallbackUnknownSender")]
    public async Task TlsCallbackCannotBorrowAnotherEndpointOrUnknownSender(string invalid)
    {
        await using var fixture = new HttpsEnhancedFixture(UaSecurityPolicies.ECC_nistP256_AesGcm);
        await fixture.StartAsync();
        var endpoint = invalid == "path" ? new Uri(HttpsEnhancedFixture.Endpoint, "/other") : new UriBuilder(HttpsEnhancedFixture.Endpoint) { Host = "other.example.test" }.Uri;
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        Assert.That(fixture.Binding.ValidateServerCertificate(invalid == "sender" ? new object() : request, fixture.TlsServer, null, SslPolicyErrors.None), Is.False);
        using var http = fixture.Server.CreateClient();
        await using var client = new UaHttpsClient(HttpsEnhancedFixture.Endpoint, http, fixture.Options());
        var error = await Assert.ThrowsAsync<UaException>(async () => await client.OpenSessionAsync(fixture.Server.Budget.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecurityChecksFailed));
        fixture.ValidateTls(); await client.OpenSessionAsync(fixture.Server.Budget.Token);
        Assert.That(HttpsClientTests.Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Server.Budget.Token)), Is.EqualTo(10));
    }

    /// <summary>增强服务器必须固定真实单叶，缺失、额外叶或损坏DER在启动前拒绝，正确后继仍能创建和读回。</summary>
    [TestCase("missing", UaStatusCodes.BadSecurityPolicyRejected, TestName = "HttpsEnhanced_ServerMissingTlsBinding")]
    [TestCase("chain", UaStatusCodes.BadCertificateInvalid, TestName = "HttpsEnhanced_ServerTlsBindingRejectsChain")]
    [TestCase("invalid", UaStatusCodes.BadCertificateInvalid, TestName = "HttpsEnhanced_ServerTlsBindingRejectsInvalidDer")]
    public async Task InvalidServerTlsConfigurationCannotStartOrConsumeTheRuntime(string invalid, uint status)
    {
        await using var fixture = new HttpsEnhancedFixture(UaSecurityPolicies.ECC_nistP256_AesGcm);
        var bytes = invalid == "missing" ? Array.Empty<byte>() : invalid == "chain"
            ? fixture.TlsServer.RawData.Concat(fixture.TlsClient.RawData).ToArray() : new[] { byte.MaxValue };
        var error = await Assert.ThrowsAsync<UaException>(async () => await fixture.StartAsync(bytes));
        Assert.That(error!.StatusCode, Is.EqualTo(status));
        await fixture.StartAsync(); fixture.ValidateTls();
        using var http = fixture.Server.CreateClient();
        await using var client = new UaHttpsClient(HttpsEnhancedFixture.Endpoint, http, fixture.Options());
        await client.OpenSessionAsync(fixture.Server.Budget.Token);
        Assert.That(HttpsClientTests.Value(await client.ReadAsync(HttpsServerFixture.ReadValue(), fixture.Server.Budget.Token)), Is.EqualTo(10));
    }

    /// <summary>独立实现Part4增强签名拼接，通道摘要为空但两个真实TLS叶摘要必须存在，角色字段顺序不能交换。</summary>
    private static byte[] SignatureInput(HttpsEnhancedFixture fixture, bool server, bool user, byte[] clientNonce, byte[] serverNonce)
    {
        var hash = fixture.Policy.Uri.Contains("384", StringComparison.Ordinal) ? HashAlgorithmName.SHA384 : HashAlgorithmName.SHA256;
        var parts = new List<byte[]> { server ? clientNonce : serverNonce };
        if (!server) parts.Add(Digest(fixture.ServerApplication, hash));
        parts.Add(Digest(fixture.TlsServer, hash));
        if (user) parts.Add(Digest(fixture.ClientApplication, hash));
        parts.Add(Digest(fixture.TlsClient, hash));
        parts.Add(server ? serverNonce : clientNonce);
        return parts.SelectMany(part => part).ToArray();
    }

    /// <summary>独立摘要只消费BCL单叶原文，不读取产品的拼接器或派生输入。</summary>
    private static byte[] Digest(X509Certificate2 certificate, HashAlgorithmName hash)
        => hash == HashAlgorithmName.SHA384 ? SHA384.HashData(certificate.RawDataMemory.Span) : SHA256.HashData(certificate.RawDataMemory.Span);

    /// <summary>BCL独立签署外部泛型激活请求，标准算法身份固定且不调用产品会话签名器。</summary>
    private static SignatureData Sign(X509Certificate2 signer, byte[] data)
    {
        using var rsa = signer.GetRSAPrivateKey();
        if (rsa != null) return new() { Algorithm = UaRsaDhSecurityPolicies.RSA_DH_AesGcm.SignatureUri,
            Signature = rsa.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1) };
        using var ecc = signer.GetECDsaPrivateKey();
        var hash = ecc!.KeySize == 384 ? HashAlgorithmName.SHA384 : HashAlgorithmName.SHA256;
        return new() { Algorithm = hash == HashAlgorithmName.SHA384 ? UaEccSecurityPolicies.ECC_nistP384.SignatureUri : UaEccSecurityPolicies.ECC_nistP256.SignatureUri,
            Signature = ecc.SignData(data, hash, DSASignatureFormat.IeeeP1363FixedFieldConcatenation) };
    }

    /// <summary>BCL直接验精确签名算法和P1363/RSA格式，不调用产品签名方法生成预期。</summary>
    private static bool Verify(X509Certificate2 signer, SignatureData signature, byte[] data)
    {
        using var rsa = signer.GetRSAPublicKey();
        if (rsa != null) return signature.Algorithm == UaRsaDhSecurityPolicies.RSA_DH_AesGcm.SignatureUri
            && rsa.VerifyData(data, signature.Signature!, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var ecc = signer.GetECDsaPublicKey();
        var hash = ecc!.KeySize == 384 ? HashAlgorithmName.SHA384 : HashAlgorithmName.SHA256;
        return signature.Algorithm == (hash == HashAlgorithmName.SHA384 ? UaEccSecurityPolicies.ECC_nistP384.SignatureUri : UaEccSecurityPolicies.ECC_nistP256.SignatureUri)
            && ecc.VerifyData(data, signature.Signature!, hash, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }
}
