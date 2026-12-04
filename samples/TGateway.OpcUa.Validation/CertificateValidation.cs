using System;
using System.Security.Cryptography.X509Certificates;

using TGateway.OpcUa.Verification;

namespace TGateway.OpcUa.Validation;

/// <summary>
/// 在 JIT 与 NativeAOT 发布物中验证真实证书、离线链及完整撤销列表，不访问系统信任库。
/// </summary>
internal static class CertificateValidation
{
    /// <summary>
    /// 验收本地私钥、三层信任、精确身份、撤销与恢复，任一错误抛出并使宿主返回失败。
    /// </summary>
    internal static void Verify()
    {
        using var fixture = new CertificateFixture();
        var clock = new CertificateClock(CertificateFixture.Now);
        UaCertificateValidator.ValidateLocalCertificate(fixture.Application, CertificateFixture.ApplicationUri,
            CertificateFixture.HostName, clock);
        var validator = new UaCertificateValidator(fixture.Options());
        validator.Validate(fixture.Application, CertificateFixture.ApplicationUri, CertificateFixture.HostName);
        validator.Validate(fixture.Application, CertificateFixture.ApplicationUri, "127.0.0.1");
        RequireStatus(() => validator.Validate(fixture.Application, "urn:wrong:application"), UaStatusCodes.BadCertificateUriInvalid);
        RequireStatus(() => validator.Validate(fixture.Application, CertificateFixture.ApplicationUri, "other.example.test"),
            UaStatusCodes.BadCertificateHostNameInvalid);
        using var publicOnly = X509CertificateLoader.LoadCertificate(fixture.Application.RawData);
        RequireStatus(() => UaCertificateValidator.ValidateLocalCertificate(publicOnly, CertificateFixture.ApplicationUri, timeProvider: clock),
            UaStatusCodes.BadCertificateInvalid);
        var revoked = fixture.Options();
        revoked.RevocationLists[0] = CertificateFixture.CreateCrl(fixture.Issuer, fixture.Application);
        RequireStatus(() => new UaCertificateValidator(revoked).Validate(fixture.Application, CertificateFixture.ApplicationUri),
            UaStatusCodes.BadCertificateRevoked);
        var badSignature = fixture.Options();
        var encoded = CertificateFixture.CreateCrl(fixture.Issuer);
        encoded[^1] ^= 1;
        badSignature.RevocationLists[0] = encoded;
        RequireStatus(() => new UaCertificateValidator(badSignature).Validate(fixture.Application, CertificateFixture.ApplicationUri),
            UaStatusCodes.BadCertificateRevocationUnknown);
        validator.Validate(fixture.Application, CertificateFixture.ApplicationUri);
        Console.WriteLine("PASS: offline certificate trust, exact SAN identity, private keys, authenticated CRLs and recovery.");
    }

    /// <summary>
    /// 只接受明确的协议错误状态，其它异常和无异常均视为失败。
    /// </summary>
    private static void RequireStatus(Action action, uint expected)
    {
        try
        {
            action();
        }
        catch (UaException exception) when (exception.StatusCode == expected)
        {
            return;
        }
        throw new InvalidOperationException("The certificate rejection status did not match the expected result.");
    }
}
