using System;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 按选定策略处理用户名密码；加密模式绑定会话挑战，明文模式校验显式许可并清理短期副本。
/// </summary>
internal static class UaUserNameToken
{
    /// <summary>
    /// 单次身份令牌密码的 UTF-8 字节预算，在任何私钥操作前限制 RSA 块数。
    /// </summary>
    internal const int MaximumPasswordLength = 1024;

    /// <summary>
    /// RSA 位数转换为线上块字节数的单位。
    /// </summary>
    private const int BitsPerByte = 8;

    /// <summary>
    /// 与冻结基线一致的长密码封装选择边界，以 UTF-8 字节数而非字符数判定。
    /// </summary>
    private const int EncryptedSecretPasswordThreshold = 64;

    /// <summary>
    /// 公开客户端按密码长度选择传统 RSA 或认证混合封装，后者绑定实际受信叶证书和本地创建时间。
    /// </summary>
    internal static UserNameIdentityToken Encrypt(UaUserNameIdentity identity, UserTokenPolicy tokenPolicy,
        UaRsaSecurityPolicy channelPolicy, RSA receiverKey, ReadOnlySpan<byte> nonce, MessageSecurityMode mode,
        ReadOnlySpan<byte> receiverCertificate, TimeProvider timeProvider)
    {
        var uri = string.IsNullOrEmpty(tokenPolicy.SecurityPolicyUri) ? channelPolicy.Uri : tokenPolicy.SecurityPolicyUri;
        if (identity.PasswordUtf8.Length <= EncryptedSecretPasswordThreshold || uri == UaSecurityPolicies.None)
            return Encrypt(identity, tokenPolicy, channelPolicy, receiverKey, nonce, mode);
        ArgumentException.ThrowIfNullOrEmpty(identity.UserName);
        var policy = UaRsaSecurityPolicy.Resolve(uri);
        return new UserNameIdentityToken
        {
            PolicyId = tokenPolicy.PolicyId,
            UserName = identity.UserName,
            Password = UaRsaEncryptedSecret.Encrypt(identity.PasswordUtf8.Span, policy, receiverKey, receiverCertificate, nonce, timeProvider)
        };
    }

    /// <summary>
    /// 为明确选择的用户名策略构造令牌；RSA 明文包含长度、密码和本次会话 nonce，尾部补齐整块。
    /// </summary>
    internal static UserNameIdentityToken Encrypt(UaUserNameIdentity identity, UserTokenPolicy tokenPolicy,
        UaRsaSecurityPolicy channelPolicy, RSA receiverKey, ReadOnlySpan<byte> nonce, MessageSecurityMode mode)
    {
        ArgumentException.ThrowIfNullOrEmpty(identity.UserName);
        if (identity.PasswordUtf8.Length > MaximumPasswordLength)
            throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The user password exceeds the identity token byte limit.");
        var uri = string.IsNullOrEmpty(tokenPolicy.SecurityPolicyUri) ? channelPolicy.Uri : tokenPolicy.SecurityPolicyUri;
        if (uri == UaSecurityPolicies.None)
        {
            return Plaintext(identity, tokenPolicy.PolicyId, mode);
        }
        var policy = UaRsaSecurityPolicy.Resolve(uri);
        UaApplicationSignature.ValidateSessionNonce(nonce, default, policy);
        var block = receiverKey.KeySize / BitsPerByte - policy.EncryptionOverhead;
        var length = checked(identity.PasswordUtf8.Length + nonce.Length);
        var plaintext = new byte[checked((sizeof(int) + length) / block * block + block)];
        try
        {
            BinaryPrimitives.WriteInt32LittleEndian(plaintext, length);
            identity.PasswordUtf8.Span.CopyTo(plaintext.AsSpan(sizeof(int)));
            nonce.CopyTo(plaintext.AsSpan(sizeof(int) + identity.PasswordUtf8.Length));
            var encrypted = new byte[UaRsaSha256.GetEncryptedLength(receiverKey, plaintext.Length, policy)];
            UaRsaSha256.EncryptAsymmetric(receiverKey, plaintext, encrypted, policy);
            return new UserNameIdentityToken
            {
                PolicyId = tokenPolicy.PolicyId,
                UserName = identity.UserName,
                Password = encrypted,
                EncryptionAlgorithm = policy.EncryptionUri
            };
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    /// <summary>
    /// None 用户令牌默认要求加密通道；显式开启的 None 通道还校验 UTF-8，返回可清零的独占密码副本。
    /// </summary>
    internal static UserNameIdentityToken Plaintext(UaUserNameIdentity identity, string? policyId, MessageSecurityMode mode, bool allowUnsecured = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(identity.UserName);
        if (identity.PasswordUtf8.Length > MaximumPasswordLength)
            throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The user password exceeds the identity token byte limit.");
        if (mode != MessageSecurityMode.SignAndEncrypt && !(mode == MessageSecurityMode.None && allowUnsecured))
            throw new UaException(UaStatusCodes.BadSecurityPolicyRejected, "An unencrypted password token requires an encrypted secure channel.");
        if (mode == MessageSecurityMode.None)
            ValidatePasswordEncoding(identity.PasswordUtf8.Span);
        return new UserNameIdentityToken { PolicyId = policyId, UserName = identity.UserName, Password = identity.PasswordUtf8.ToArray() };
    }

    /// <summary>
    /// 在已明确允许的 None 用户名入口校验令牌和 UTF-8，再借给凭据验证器；所有退出路径清零独占副本。
    /// </summary>
    internal static void ValidateUnsecured(UserNameIdentityToken token, UaUserNameValidator? validator)
    {
        try
        {
            if (validator == null || token.PolicyId != "username" || string.IsNullOrEmpty(token.UserName) || !string.IsNullOrEmpty(token.EncryptionAlgorithm)
                || token.Password == null || token.Password.Length > MaximumPasswordLength)
                throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The username token does not match the unsecured endpoint policy.");
            ValidatePasswordEncoding(token.Password);
            if (!validator(token.UserName, token.Password))
                throw new UaException(UaStatusCodes.BadUserAccessDenied, "The session user credentials were rejected.");
        }
        finally
        {
            if (token.Password != null) CryptographicOperations.ZeroMemory(token.Password);
        }
    }

    /// <summary>
    /// None 用户名密码按 UTF-8 解释，只校验编码而不创建明文字符串。
    /// </summary>
    private static void ValidatePasswordEncoding(ReadOnlySpan<byte> password)
    {
        try { UaBinaryFieldValidation.Utf8.GetCharCount(password); }
        catch (DecoderFallbackException exception)
        {
            throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The unsecured user password must contain valid UTF-8 bytes.", exception);
        }
    }

    /// <summary>
    /// 在私钥解密前核对算法和块数预算；明文长度及完整 nonce 通过后才借给业务验证器，退出即清零。
    /// </summary>
    internal static void Validate(UserNameIdentityToken token, UaRsaSecurityPolicy policy, RSA receiverKey,
        ReadOnlySpan<byte> nonce, UaUserNameValidator validator, ReadOnlySpan<byte> receiverCertificate = default, TimeProvider? timeProvider = null)
    {
        if (string.IsNullOrEmpty(token.UserName) || token.Password == null || token.Password.Length == 0
            || nonce.Length < policy.SessionNonceLength || nonce.Length > UaApplicationSignature.MaximumNonceLength)
            throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "Invalid encrypted username identity token.");
        if (string.IsNullOrEmpty(token.EncryptionAlgorithm))
        {
            if (receiverCertificate.IsEmpty)
                throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The encrypted secret requires the receiving certificate.");
            try
            {
                UaRsaEncryptedSecret.Validate(token.Password, token.UserName, policy, receiverKey, receiverCertificate,
                    nonce, timeProvider ?? TimeProvider.System, validator);
            }
            catch (UaException exception) when (exception.StatusCode == UaStatusCodes.BadDecodingError)
            {
                throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The encrypted secret format is invalid.", exception);
            }
            return;
        }
        if (token.EncryptionAlgorithm != policy.EncryptionUri)
            throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The username identity token encryption algorithm is invalid.");
        var block = receiverKey.KeySize / BitsPerByte;
        var plainBlock = block - policy.EncryptionOverhead;
        var maximumBlocks = checked((sizeof(int) + MaximumPasswordLength + nonce.Length) / plainBlock + 1);
        if (token.Password.Length % block != 0 || token.Password.Length / block > maximumBlocks)
            throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The username identity token has an invalid ciphertext length.");
        var plaintext = new byte[checked(token.Password.Length / block * plainBlock)];
        try
        {
            var written = UaRsaSha256.DecryptAsymmetric(receiverKey, token.Password, plaintext, policy);
            if (written < sizeof(int))
                throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The username identity token is truncated.");
            var length = BinaryPrimitives.ReadInt32LittleEndian(plaintext);
            if (length < nonce.Length || length > written - sizeof(int) || length - nonce.Length > MaximumPasswordLength
                || !CryptographicOperations.FixedTimeEquals(plaintext.AsSpan(sizeof(int) + length - nonce.Length, nonce.Length), nonce))
                throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The username identity token does not contain the current session challenge.");
            if (!validator(token.UserName, plaintext.AsSpan(sizeof(int), length - nonce.Length)))
                throw new UaException(UaStatusCodes.BadUserAccessDenied, "The username or password was rejected.");
        }
        catch (UaException exception) when (exception.StatusCode == UaStatusCodes.BadSecurityChecksFailed)
        {
            throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The username identity token could not be decrypted.", exception);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }
}
