using System;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;

using BenchmarkDotNet.Attributes;

using OfficialCertificate = Opc.Ua.Security.Certificates.Certificate;
using OfficialValidationOptions = Opc.Ua.Security.Certificates.CertificateValidationOptions;

namespace TOpcUa.Benchmarks;

/// <summary>
/// 对同一用户叶和独立签名比较完整证明与显式信任检查，双方均不缓存验证结果或访问证书目录。
/// </summary>
[MemoryDiagnoser]
public class UserCertificateValidationBenchmarks
{
    /// <summary>
    /// 每项策略分别覆盖实际 PKCS1 或 PSS 证明，不能从单个签名算法推定全部策略。
    /// </summary>
    [Params(UaSecurityPolicies.Basic256Sha256, UaSecurityPolicies.Aes128_Sha256_RsaOaep, UaSecurityPolicies.Aes256_Sha256_RsaPss)]
    public string PolicyUri { get; set; } = UaSecurityPolicies.Basic256Sha256;

    /// <summary>
    /// 两个实际 RSA 尺寸覆盖当前产品最小与最大用户密钥边界。
    /// </summary>
    [Params(2048, 4096)]
    public int KeySize { get; set; }

    /// <summary>
    /// 只由当前基准场景持有的用户身份，不向任何服务端传递私钥。
    /// </summary>
    private X509Certificate2 _user = null!;

    /// <summary>
    /// 服务器证书原文是用户签名输入，两侧必须包含其完整字节。
    /// </summary>
    private byte[] _server = null!;

    /// <summary>
    /// 当前固定挑战由两侧按原文验证，不用随机生成开销影响计量。
    /// </summary>
    private byte[] _nonce = null!;

    /// <summary>
    /// 新库真实生产策略计划及源生成的用户令牌和签名。
    /// </summary>
    private UaRsaSecurityPolicy _policy = null!;

    /// <summary>
    /// 用户 DER 输入在计量外固定，解析和验证仍由每次操作负责。
    /// </summary>
    private Protocol.X509IdentityToken _candidate = null!;

    /// <summary>
    /// 两侧使用同一份 BCL 签署的独立证明，不分别生成不同负载。
    /// </summary>
    private Protocol.SignatureData _signature = null!;

    /// <summary>
    /// 生产用户认证入口包括独立信任、用途、时间和最终精确账户比较。
    /// </summary>
    private UaUserCertificateAuthentication _authentication = null!;

    /// <summary>
    /// 官方原始证明处理器每次从线上 DER 物化公开用户证书。
    /// </summary>
    private Opc.Ua.X509IdentityTokenHandler _official = null!;

    /// <summary>
    /// 官方签名模型与源生成模型承载相同字节及算法 URI。
    /// </summary>
    private Opc.Ua.SignatureData _officialSignature = null!;

    /// <summary>
    /// 官方验证管理器独占当前场景，使用公开的单次信任作用域避免系统存储和结果缓存。
    /// </summary>
    private Opc.Ua.CertificateManager _manager = null!;

    /// <summary>
    /// 显式用户信任与签名用途保持原始官方校验，不通过错误接受回调绕过检查。
    /// </summary>
    private OfficialValidationOptions _options = null!;

    /// <summary>
    /// 固定程序集、用户身份及独立签名，两侧在计量前必须认证同一输入并返回同一有效期。
    /// </summary>
    [GlobalSetup]
    public async Task Setup()
    {
        BenchmarkReference.Verify();
        BenchmarkReference.VerifyCore();
        BenchmarkReference.VerifyIdentityComponents();
        _policy = UaRsaSecurityPolicy.Resolve(PolicyUri);
        using var key = RSA.Create(KeySize);
        var request = new CertificateRequest("CN=UserCertificateBenchmark", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection
        {
            new Oid(UaCertificateOids.ClientAuthentication)
        }, false));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        _user = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(7));
        using var serverKey = RSA.Create(2048);
        var serverRequest = new CertificateRequest("CN=UserProofServer", serverKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var serverCertificate = serverRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(7));
        _server = serverCertificate.RawData;
        _nonce = new byte[32];
        for (var index = 0; index < _nonce.Length; index++)
            _nonce[index] = (byte)(index + 1);
        var proof = new byte[_server.Length + _nonce.Length];
        _server.CopyTo(proof, 0);
        _nonce.CopyTo(proof, _server.Length);
        var signature = key.SignData(proof, HashAlgorithmName.SHA256,
            PolicyUri == UaSecurityPolicies.Aes256_Sha256_RsaPss ? RSASignaturePadding.Pss : RSASignaturePadding.Pkcs1);
        _candidate = new Protocol.X509IdentityToken { PolicyId = "certificate", CertificateData = _user.RawData };
        _signature = new Protocol.SignatureData { Algorithm = _policy.SignatureUri, Signature = signature };
        _official = new Opc.Ua.X509IdentityTokenHandler(new Opc.Ua.X509IdentityToken
        {
            PolicyId = "certificate",
            CertificateData = Opc.Ua.ByteString.Create(_candidate.CertificateData)
        });
        _officialSignature = new Opc.Ua.SignatureData { Algorithm = _policy.SignatureUri, Signature = Opc.Ua.ByteString.Create(signature) };
        _authentication = new UaUserCertificateAuthentication
        {
            CertificateValidator = new UaCertificateValidator(new UaCertificateValidationOptions { TrustedCertificates = new[] { _user } }),
            Validator = ValidateAccount
        };
        _manager = new Opc.Ua.CertificateManager(new BenchmarkTelemetry());
        _options = new OfficialValidationOptions
        {
            TrustScope = new Opc.Ua.Security.Certificates.CertificateValidationScope(new[] { Opc.Ua.ByteString.Create(_candidate.CertificateData) }),
            ValidateForSigning = true,
            AutoAcceptUntrustedCertificates = false,
            RejectUnknownRevocationStatus = true,
            RejectSHA1SignedCertificates = true,
            MinimumCertificateKeySize = 2048,
            AllowCertificateDownload = false,
            RecordRejectedCertificates = false,
            AcceptError = static (_, _) => false
        };
        var expected = _user.NotAfter.ToUniversalTime();
        if (await OfficialValidate() != expected || FoundationValidate() != expected)
            throw new InvalidOperationException("The certificate validation benchmark did not authenticate the same user and expiry.");
    }

    /// <summary>
    /// 官方完整用户证明、签名用途与独立信任校验，计入服务器证书与挑战拼接以及公开叶生命周期。
    /// </summary>
    [Benchmark(Baseline = true)]
    public async ValueTask<DateTime> OfficialValidate()
    {
        var data = new byte[_server.Length + _nonce.Length];
        _server.CopyTo(data, 0);
        _nonce.CopyTo(data, _server.Length);
        if (!await _official.VerifyAsync(data, _officialSignature, PolicyUri))
            throw new InvalidOperationException("The official user signature was rejected.");
        using var certificate = OfficialCertificate.FromRawData(((Opc.Ua.X509IdentityToken)_official.Token).CertificateData);
        using var chain = new Opc.Ua.Security.Certificates.CertificateCollection { certificate };
        var result = await _manager.ValidateAsync(chain, Opc.Ua.Security.Certificates.TrustListIdentifier.Users, _options);
        if (!result.IsValid || !certificate.RawData.AsSpan().SequenceEqual(_candidate.CertificateData))
            throw new InvalidOperationException("The official user certificate or account was rejected.");
        return certificate.NotAfter.ToUniversalTime();
    }

    /// <summary>
    /// 新库执行当前服务器生产认证路径，包含 DER、证明、用途、信任、有效期与精确账户回调。
    /// </summary>
    [Benchmark]
    public DateTime FoundationValidate()
    {
        return UaUserCertificateToken.Validate(_candidate, _signature, _policy, _server, _nonce, _authentication);
    }

    /// <summary>
    /// 两侧最终授权消费者只接受完整用户 DER，不以 Subject 或受信应用证书替代用户。
    /// </summary>
    private bool ValidateAccount(X509Certificate2 certificate)
    {
        return certificate.RawDataMemory.Span.SequenceEqual(_candidate.CertificateData);
    }

    /// <summary>
    /// 回收当前场景的官方管理器和用户私钥，不保留跨场景信任或本机证书存储。
    /// </summary>
    [GlobalCleanup]
    public void Cleanup()
    {
        _manager?.Dispose();
        _user?.Dispose();
    }
}
