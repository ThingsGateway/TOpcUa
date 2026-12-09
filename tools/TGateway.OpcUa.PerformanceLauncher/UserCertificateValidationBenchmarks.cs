using System;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace TGateway.OpcUa.PerformanceLauncher;

/// <summary>准备本库用户证书认证的独立签名、显式信任和精确账户回调。</summary>
internal sealed partial class UserCertificateValidationBenchmarks
{
    /// <summary>用户证书由当前场景独占，生命周期覆盖所有认证操作。</summary>
    private X509Certificate2 _user = null!;

    /// <summary>密钥规模和签名算法来自原参数，正式调用仍执行完整生产认证路径。</summary>
    internal void Prepare()
    {
        _policy = UaRsaSecurityPolicy.Resolve(PolicyUri);
        using var key = RSA.Create(KeySize);
        var request = new CertificateRequest("CN=UserCertificateBenchmark", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new(UaCertificateOids.ClientAuthentication) }, false));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        _user = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(7));
        using var serverKey = RSA.Create(2048);
        var serverRequest = new CertificateRequest("CN=UserProofServer", serverKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var serverCertificate = serverRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(7));
        _server = serverCertificate.RawData;
        _nonce = new byte[_policy.NonceLength];
        for (var index = 0; index < _nonce.Length; index++) _nonce[index] = (byte)(index + 1);
        var proof = new byte[_server.Length + _nonce.Length];
        _server.CopyTo(proof, 0);
        _nonce.CopyTo(proof, _server.Length);
        var signature = key.SignData(proof, HashAlgorithmName.SHA256,
            PolicyUri == UaSecurityPolicies.Aes256_Sha256_RsaPss ? RSASignaturePadding.Pss : RSASignaturePadding.Pkcs1);
        _candidate = new Protocol.X509IdentityToken { PolicyId = "certificate", CertificateData = _user.RawData };
        _signature = new Protocol.SignatureData { Algorithm = _policy.SignatureUri, Signature = signature };
        _authentication = new UaUserCertificateAuthentication
        {
            CertificateValidator = new UaCertificateValidator(new UaCertificateValidationOptions { TrustedCertificates = new[] { _user } }),
            Validator = ValidateAccount
        };
    }

    /// <summary>场景结束后释放用户证书及其私钥，信任列表不跨场景复用。</summary>
    internal void Cleanup() => _user?.Dispose();
}
