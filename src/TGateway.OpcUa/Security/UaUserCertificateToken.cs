using System;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 认证当前会话挑战上的用户证书证明，短期叶句柄只在同步验证期间存在。
/// </summary>
internal static class UaUserCertificateToken
{
    /// <summary>
    /// 单份叶 DER 必须完整消费；证明和信任全部通过前不得执行账户回调。
    /// </summary>
    internal static DateTime Validate(X509IdentityToken token, SignatureData? signature, UaSecurityPolicy policy,
        ReadOnlySpan<byte> serverCertificate, ReadOnlySpan<byte> nonce, UaUserCertificateAuthentication authentication,
        UaSessionSignatureData? proof = null, Action<X509Certificate2>? validatedIdentity = null,
        UaCertificateValidator? validator = null, Action<X509Certificate2>? rejectedIdentity = null)
    {
        if (token.CertificateData == null || token.CertificateData.Length == 0
            || token.CertificateData.Length > UaCertificateChain.MaximumCertificateLength)
            throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The user certificate encoding is missing or exceeds its limit.");
        X509Certificate2 certificate;
        try
        {
            certificate = X509CertificateLoader.LoadCertificate(token.CertificateData);
        }
        catch (CryptographicException)
        {
            throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The user identity does not contain a valid certificate.");
        }
        using (certificate)
        {
            if (!certificate.RawDataMemory.Span.SequenceEqual(token.CertificateData))
                throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The user identity must contain exactly one DER certificate.");
            try
            {
                policy.VerifyApplication(certificate, signature, proof.HasValue ? proof.Value.Prefix.Span : serverCertificate,
                    proof.HasValue ? proof.Value.Nonce.Span : nonce);
            }
            catch (UaException exception) when (exception.StatusCode == UaStatusCodes.BadApplicationSignatureInvalid)
            {
                throw new UaException(UaStatusCodes.BadUserSignatureInvalid, "The user signature does not match its certificate and session challenge.");
            }
            catch (UaException exception) when (exception.StatusCode == UaStatusCodes.BadCertificateUseNotAllowed)
            {
                throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The user certificate key does not match the selected identity policy.");
            }
            try
            {
                (validator ?? authentication.CertificateValidator).ValidateUserCertificate(certificate, policy.Uri, validatedIdentity);
            }
            catch (UaException exception)
            {
                rejectedIdentity?.Invoke(certificate);
                throw new UaException(exception.StatusCode == UaStatusCodes.BadCertificateUseNotAllowed
                    ? UaStatusCodes.BadIdentityTokenInvalid : UaStatusCodes.BadIdentityTokenRejected,
                    "The user certificate was rejected by its certificate validation policy.");
            }
            if (!authentication.Validator(certificate))
                throw new UaException(UaStatusCodes.BadUserAccessDenied, "The user certificate was rejected by the account validator.");
            return certificate.NotAfter.ToUniversalTime();
        }
    }
}
