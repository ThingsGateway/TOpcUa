using System;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 公开客户端对接脚本TCP服务器，证明用户名覆盖策略在Create之前选定，且创建响应不能悄然更换策略。
/// </summary>
public sealed class EccClientPolicyTests
{
    /// <summary>
    /// 同族P384应用证书可服务P256通道和P384用户封装，两个方向均必须请求正确曲线。
    /// </summary>
    [TestCase(false, false, MessageSecurityMode.Sign, TestName = "EccUserOverride_Nist_Sign")]
    [TestCase(false, false, MessageSecurityMode.SignAndEncrypt, TestName = "EccUserOverride_Nist_Encrypt")]
    [TestCase(true, false, MessageSecurityMode.Sign, TestName = "EccUserOverride_Brainpool_Sign")]
    [TestCase(true, false, MessageSecurityMode.SignAndEncrypt, TestName = "EccUserOverride_Brainpool_Encrypt")]
    [TestCase(false, true, MessageSecurityMode.Sign, TestName = "EccUserOverride_Nist_RejectChangeSign")]
    [TestCase(false, true, MessageSecurityMode.SignAndEncrypt, TestName = "EccUserOverride_Nist_RejectChangeEncrypt")]
    [TestCase(true, true, MessageSecurityMode.Sign, TestName = "EccUserOverride_Brainpool_RejectChangeSign")]
    [TestCase(true, true, MessageSecurityMode.SignAndEncrypt, TestName = "EccUserOverride_Brainpool_RejectChangeEncrypt")]
    public async Task UserPolicyIsSelectedBeforeCreateAndCannotChangeBeforeCredentials(bool brainpool, bool changed, MessageSecurityMode mode)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var fixture = new SecurityHandshakeFixture();
        var curve = brainpool ? ECCurve.NamedCurves.brainpoolP384r1 : ECCurve.NamedCurves.nistP384;
        var channelPolicy = brainpool ? UaEccSecurityPolicies.ECC_brainpoolP256r1 : UaEccSecurityPolicies.ECC_nistP256;
        var userPolicy = brainpool ? UaEccSecurityPolicies.ECC_brainpoolP384r1 : UaEccSecurityPolicies.ECC_nistP384;
        using var clientCertificate = fixture.Certificates.CreateEllipticApplication(curve, SecurityHandshakeFixture.ClientUri);
        using var serverCertificate = fixture.Certificates.CreateEllipticApplication(curve, SecurityHandshakeFixture.ServerUri);
        using var server = new UaSecureTestServer(fixture, mode, channelPolicy, serverCertificate, clientCertificate);
        var serving = server.ServeEccUserPolicyAsync(userPolicy, changed, timeout.Token);
        await using (var client = new UaClient
        {
            ApplicationUri = SecurityHandshakeFixture.ClientUri,
            TimeProvider = fixture.Clock,
            UserIdentity = new UaUserNameIdentity { UserName = "policy-operator", PasswordUtf8 = "policy-password-中文"u8.ToArray() },
            Security = new UaClientSecurityOptions
            {
                ApplicationCertificate = clientCertificate,
                ApplicationCertificateChain = CertificateFixture.EncodeChain(clientCertificate, fixture.Certificates.Issuer),
                ServerCertificate = CertificateFixture.EncodeChain(serverCertificate, fixture.Certificates.Issuer),
                ServerApplicationUri = SecurityHandshakeFixture.ServerUri,
                CertificateValidator = fixture.Validator,
                SecurityMode = mode,
                SecurityPolicyUri = channelPolicy.Uri
            }
        })
        {
            await client.ConnectAsync(server.Endpoint, timeout.Token);
            if (changed)
            {
                var rejected = await Assert.ThrowsAsync<UaException>(async () => await client.OpenSessionAsync(timeout.Token));
                Assert.That(rejected!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecurityPolicyRejected));
                Assert.That(client.AuthenticationToken.IsNull, Is.True);
            }
            else
            {
                await client.OpenSessionAsync(timeout.Token);
                var response = await client.ReadAsync(new ReadRequest
                {
                    TimestampsToReturn = TimestampsToReturn.Neither,
                    NodesToRead = new[] { new ReadValueId { NodeId = UaNodeIds.ServerState, AttributeId = UaAttributeIds.Value } }
                }, timeout.Token);
                Assert.That(response.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
                Assert.That(response.Results[0].Value?.Value, Is.EqualTo(ulong.MaxValue));
            }
        }
        await serving;
    }
}
