using System;
using System.Security.Cryptography;
using System.Text;

using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>只在认证或改密时使用的盐散列计算，临时密码字节在返回前清除。</summary>
internal static class UaUserCredential
{
    /// <summary>工作因子的缺省值及加载上限限制认证CPU预算。</summary>
    internal const int DefaultIterations = 210000, MinimumIterations = 10000, MaximumIterations = 1000000;
    /// <summary>盐与派生密钥均使用SHA256尺寸，持久化时执行精确检查。</summary>
    internal const int SaltLength = 32, HashLength = 32;
    /// <summary>一个UTF16代码单元最多对应三个UTF8字节，检查时不先分配编码缓冲。</summary>
    private const int MaximumUtf8BytesPerCharacter = 3;
    /// <summary>拒绝孤立代理和不完整UTF8，不能把不同密码折叠为替换字符。</summary>
    internal static readonly UTF8Encoding Utf8 = new(false, true);

    /// <summary>在预算内验证密码策略后创建独立随机盐和散列，不保存明文。</summary>
    internal static UaStoredUser Create(string name, string? password, UserConfigurationMask configuration, string? description, UaUserManagementOptions options)
    {
        if (password == null || password.Length < options.MinimumPasswordLength || password.Length > options.MaximumPasswordLength)
            throw InvalidPassword();
        var upper = false; var lower = false; var digit = false; var special = false;
        foreach (var character in password.EnumerateRunes())
        {
            upper |= character.Value is >= 'A' and <= 'Z'; lower |= character.Value is >= 'a' and <= 'z'; digit |= character.Value is >= '0' and <= '9';
            special |= !Rune.IsLetterOrDigit(character);
        }
        var flags = options.PasswordOptions;
        if ((flags & PasswordOptionsMask.RequiresUpperCaseCharacters) != 0 && !upper
            || (flags & PasswordOptionsMask.RequiresLowerCaseCharacters) != 0 && !lower
            || (flags & PasswordOptionsMask.RequiresDigitCharacters) != 0 && !digit
            || (flags & PasswordOptionsMask.RequiresSpecialCharacters) != 0 && !special) throw InvalidPassword();
        byte[] bytes;
        try { bytes = Utf8.GetBytes(password); }
        catch (EncoderFallbackException) { throw InvalidPassword(); }
        try
        {
            var salt = RandomNumberGenerator.GetBytes(SaltLength);
            return new()
            {
                UserName = name,
                Configuration = (uint)configuration,
                Description = description,
                Salt = salt,
                Hash = Rfc2898DeriveBytes.Pbkdf2(bytes, salt, options.PasswordIterations, HashAlgorithmName.SHA256, HashLength),
                Iterations = options.PasswordIterations
            };
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    /// <summary>有界认证使用栈上派生密钥和固定时间比较，不为每次登录创建派生密钥数组。</summary>
    internal static bool Verify(UaStoredUser user, ReadOnlySpan<byte> password, UaUserManagementOptions options)
    {
        if (password.Length > (long)options.MaximumPasswordLength * MaximumUtf8BytesPerCharacter) return false;
        try { if (Utf8.GetCharCount(password) > options.MaximumPasswordLength) return false; }
        catch (DecoderFallbackException) { return false; }
        Span<byte> hash = stackalloc byte[HashLength];
        try
        {
            Rfc2898DeriveBytes.Pbkdf2(password, user.Salt, hash, user.Iterations, HashAlgorithmName.SHA256);
            return CryptographicOperations.FixedTimeEquals(hash, user.Hash);
        }
        finally { CryptographicOperations.ZeroMemory(hash); }
    }

    /// <summary>方法传入的旧密码同样严格编码并清除字节，非法文本按无效凭据处理。</summary>
    internal static bool Verify(UaStoredUser user, string? password, UaUserManagementOptions options)
    {
        if (password == null || password.Length > options.MaximumPasswordLength) return false;
        byte[] bytes;
        try { bytes = Utf8.GetBytes(password); } catch (EncoderFallbackException) { return false; }
        try { return Verify(user, bytes, options); } finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    /// <summary>密码不符合广告策略时只返回状态，不把密码内容写入诊断。</summary>
    private static UaException InvalidPassword() => new(UaStatusCodes.BadOutOfRange, "The password does not satisfy the configured password policy.");
}
