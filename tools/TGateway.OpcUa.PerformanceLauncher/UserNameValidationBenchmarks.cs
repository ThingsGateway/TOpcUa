using System;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.PerformanceLauncher;

/// <summary>准备本库密码令牌，保留短密码 RSA 与长密码混合封装两种负载。</summary>
internal sealed partial class UserNameValidationBenchmarks
{
    /// <summary>接收证书和挑战由当前场景拥有，正式验证调用保持原方法。</summary>
    internal void Prepare()
    {
        _policy = UaRsaSecurityPolicy.Resolve(PolicyUri);
        _password = new byte[PasswordLength];
        _nonce = new byte[_policy.NonceLength];
        for (var index = 0; index < _password.Length; index++) _password[index] = (byte)('A' + index % 26);
        for (var index = 0; index < _nonce.Length; index++) _nonce[index] = (byte)(index + 1);
        using var rsa = RSA.Create(_policy.MinimumKeyLength);
        var request = new CertificateRequest("CN=UserNameBenchmark", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        _certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        _candidate = UaUserNameToken.Encrypt(new UaUserNameIdentity { UserName = "benchmark-operator", PasswordUtf8 = _password },
            new UserTokenPolicy { PolicyId = "username", TokenType = UserTokenType.UserName, SecurityPolicyUri = PolicyUri },
            _policy, rsa, _nonce, MessageSecurityMode.SignAndEncrypt, _certificate.RawDataMemory.Span, TimeProvider.System);
        _validator = ValidateCredentials;
    }

    /// <summary>释放本次证书并清除密码和挑战；准备失败时也允许安全退场。</summary>
    internal void Cleanup()
    {
        _certificate?.Dispose();
        if (_password != null) CryptographicOperations.ZeroMemory(_password);
        if (_nonce != null) CryptographicOperations.ZeroMemory(_nonce);
    }
}
