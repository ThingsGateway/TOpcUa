using System;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;

using BenchmarkDotNet.Attributes;

using OfficialCertificate = Opc.Ua.Security.Certificates.Certificate;
using OfficialUserToken = Opc.Ua.UserNameIdentityToken;

namespace TOpcUa.Benchmarks;

/// <summary>
/// 对相同官方密文和接收证书验证精确密码；短密码为传统 RSA 格式，长密码为 RSAEncryptedSecret。
/// </summary>
[MemoryDiagnoser]
public class UserNameValidationBenchmarks
{
    /// <summary>
    /// 各策略必须使用自己的 RSA 解密和 AES 材料长度，不把三策略结果混成单个比例。
    /// </summary>
    [Params(UaSecurityPolicies.Basic256Sha256, UaSecurityPolicies.Aes128_Sha256_RsaOaep, UaSecurityPolicies.Aes256_Sha256_RsaPss)]
    public string PolicyUri { get; set; } = UaSecurityPolicies.Basic256Sha256;

    /// <summary>
    /// 两个尺寸分别覆盖官方传统密码格式和新版封装的完整密码上限。
    /// </summary>
    [Params(32, 1024)]
    public int PasswordLength { get; set; }

    /// <summary>
    /// 接收方 BCL 证书由当前场景独占，每次验证仍获取自己的私钥句柄。
    /// </summary>
    private X509Certificate2 _certificate = null!;

    /// <summary>
    /// 官方接收方从同一证书导出建立，不让两侧密钥强度或证书内容不同。
    /// </summary>
    private OfficialCertificate _officialCertificate = null!;

    /// <summary>
    /// 已生成的固定策略计划，测量不额外解析客户端配置。
    /// </summary>
    private UaRsaSecurityPolicy _policy = null!;

    /// <summary>
    /// 同一场景的精确原始密码，数据构造位于计量之外。
    /// </summary>
    private byte[] _password = null!;

    /// <summary>
    /// 双方验证同一会话挑战，当前基准不模拟会话状态或线上重放。
    /// </summary>
    private byte[] _nonce = null!;

    /// <summary>
    /// 官方 nonce 包装和其长度校验在计量前建立，不关闭原始验证流程。
    /// </summary>
    private Opc.Ua.Nonce _officialNonce = null!;

    /// <summary>
    /// 官方解密器重复消费同一输入；每次结果都校验并立即清零，不累计密码数组。
    /// </summary>
    private Opc.Ua.UserNameIdentityTokenHandler _official = null!;

    /// <summary>
    /// 新库通过源生成模型消费相同密文，不在计量窗口生成另一套工作负载。
    /// </summary>
    private Protocol.UserNameIdentityToken _candidate = null!;

    /// <summary>
    /// 官方上下文保留真实安全策略和格式校验，日志使用现有无输出工厂。
    /// </summary>
    private Opc.Ua.IServiceMessageContext _context = null!;

    /// <summary>
    /// 复用实例方法委托，避免把无关的每次委托分配放入新库验证路径。
    /// </summary>
    private UaUserNameValidator _validator = null!;

    /// <summary>
    /// 固定实际程序集、同一证书和官方编码输入；两种路径必须在计量前精确验证成功。
    /// </summary>
    [GlobalSetup]
    public async Task Setup()
    {
        BenchmarkReference.Verify();
        BenchmarkReference.VerifyCore();
        BenchmarkReference.VerifyIdentityComponents();
        _policy = UaRsaSecurityPolicy.Resolve(PolicyUri);
        _password = new byte[PasswordLength];
        _nonce = new byte[_policy.NonceLength];
        for (var index = 0; index < _password.Length; index++)
            _password[index] = (byte)('A' + index % 26);
        for (var index = 0; index < _nonce.Length; index++)
            _nonce[index] = (byte)(index + 1);
        using var rsa = RSA.Create(_policy.MinimumKeyLength);
        var request = new CertificateRequest("CN=UserNameBenchmark", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        _certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        _officialCertificate = new OfficialCertificate(_certificate.Export(X509ContentType.Pfx), (string?)null,
            X509KeyStorageFlags.EphemeralKeySet | X509KeyStorageFlags.Exportable);
        _officialNonce = Opc.Ua.Nonce.CreateNonce(PolicyUri, _nonce);
        _context = Opc.Ua.ServiceMessageContext.CreateEmpty(new BenchmarkTelemetry());
        var encoder = new Opc.Ua.UserNameIdentityTokenHandler("benchmark-operator", _password);
        encoder.UpdatePolicy(new Opc.Ua.UserTokenPolicy { PolicyId = "username", TokenType = Opc.Ua.UserTokenType.UserName, SecurityPolicyUri = PolicyUri });
        await encoder.EncryptAsync(_officialCertificate, _nonce, PolicyUri, _context);
        var input = (OfficialUserToken)encoder.Token;
        _official = new Opc.Ua.UserNameIdentityTokenHandler(input);
        _candidate = new Protocol.UserNameIdentityToken
        {
            PolicyId = input.PolicyId,
            UserName = input.UserName,
            Password = input.Password.ToArray(),
            EncryptionAlgorithm = input.EncryptionAlgorithm
        };
        if (encoder.DecryptedPassword != null)
            CryptographicOperations.ZeroMemory(encoder.DecryptedPassword);
        _validator = ValidateCredentials;
        if (!await OfficialValidate() || !FoundationValidate())
            throw new InvalidOperationException("The password validation benchmark did not authenticate the same input.");
    }

    /// <summary>
    /// 原始官方处理器完成解密、认证、nonce 和格式检查，再执行精确凭据比较并清除其输出。
    /// </summary>
    [Benchmark(Baseline = true)]
    public async ValueTask<bool> OfficialValidate()
    {
        await _official.DecryptAsync(_officialCertificate, _officialNonce, PolicyUri, _context);
        try
        {
            return _official.DecryptedPassword != null && ValidateCredentials(_official.UserName, _official.DecryptedPassword);
        }
        finally
        {
            if (_official.DecryptedPassword != null)
                CryptographicOperations.ZeroMemory(_official.DecryptedPassword);
            _official.DecryptedPassword = null;
        }
    }

    /// <summary>
    /// 完整生产解密和认证后借用密码执行同一比较，私钥句柄获取与释放也计入每次操作。
    /// </summary>
    [Benchmark]
    public bool FoundationValidate()
    {
        using var key = _certificate.GetRSAPrivateKey()!;
        UaUserNameToken.Validate(_candidate, _policy, key, _nonce, _validator, _certificate.RawDataMemory.Span);
        return true;
    }

    /// <summary>
    /// 两侧最终消费者要求相同用户名及完整原始密码，不要求额外持有解密数组。
    /// </summary>
    private bool ValidateCredentials(string name, ReadOnlySpan<byte> password)
    {
        return name == "benchmark-operator" && password.SequenceEqual(_password);
    }

    /// <summary>
    /// 场景退出后清除密码和挑战并释放两种证书包装，不保留跨场景秘密。
    /// </summary>
    [GlobalCleanup]
    public void Cleanup()
    {
        _officialNonce?.Dispose();
        _officialCertificate?.Dispose();
        _certificate?.Dispose();
        if (_password != null)
            CryptographicOperations.ZeroMemory(_password);
        if (_nonce != null)
            CryptographicOperations.ZeroMemory(_nonce);
    }
}
