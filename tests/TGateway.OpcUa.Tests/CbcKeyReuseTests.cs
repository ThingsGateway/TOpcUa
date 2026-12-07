using System;
using System.Linq;
using System.Security.Cryptography;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 用独立BCL结果验证同代CBC重复使用、缓冲边界及失败后的密钥生命周期。
/// </summary>
public sealed class CbcKeyReuseTests
{
    /// <summary>
    /// 首尾保护字节用于检测原位加解密是否写出当前消息范围。
    /// </summary>
    private const byte Guard = 213;

    /// <summary>
    /// 不同长度交替复用同代密码实例，每帧仍等于从初始向量开始的独立BCL结果。
    /// </summary>
    [TestCase(UaSecurityPolicies.Basic128Rsa15)]
    [TestCase(UaSecurityPolicies.Basic256)]
    [TestCase(UaSecurityPolicies.Basic256Sha256)]
    [TestCase(UaSecurityPolicies.Aes128_Sha256_RsaOaep)]
    [TestCase(UaSecurityPolicies.Aes256_Sha256_RsaPss)]
    public void RepeatedFramesRestartFromTheTokenInitializationVector(string uri)
    {
        var policy = UaRsaSecurityPolicy.Resolve(uri);
        var material = RandomNumberGenerator.GetBytes(policy.KeyMaterialLength);
        using var sender = new UaSymmetricKeys(material.ToArray(), policy, MessageSecurityMode.SignAndEncrypt, false);
        using var receiver = new UaSymmetricKeys(material.ToArray(), policy, MessageSecurityMode.SignAndEncrypt, true);
        using var reference = Aes.Create();
        reference.SetKey(material.AsSpan(policy.SignatureKeyLength, policy.EncryptionKeyLength));
        var iv = material.AsSpan(policy.SignatureKeyLength + policy.EncryptionKeyLength, policy.InitializationVectorLength).ToArray();
        foreach (var blocks in new[] { 1, 17, 2, 1, 256, 2 })
        {
            var plaintext = RandomNumberGenerator.GetBytes(blocks * policy.BlockLength);
            var expected = reference.EncryptCbc(plaintext, iv, PaddingMode.None);
            var buffer = Enumerable.Repeat(Guard, plaintext.Length + 2).ToArray();
            plaintext.CopyTo(buffer, 1);
            sender.TransformCbc(buffer.AsMemory(1, plaintext.Length));
            Assert.That(buffer.AsSpan(1, plaintext.Length).SequenceEqual(expected), Is.True);
            Assert.That(buffer[0], Is.EqualTo(Guard));
            Assert.That(buffer[^1], Is.EqualTo(Guard));
            receiver.TransformCbc(buffer.AsMemory(1, plaintext.Length));
            Assert.That(buffer.AsSpan(1, plaintext.Length).SequenceEqual(plaintext), Is.True);
            Assert.That(buffer[0], Is.EqualTo(Guard));
            Assert.That(buffer[^1], Is.EqualTo(Guard));
        }
        Assert.That(sender.Material, Is.EqualTo(material));
        Assert.That(receiver.Material, Is.EqualTo(material));
    }

    /// <summary>
    /// 提供程序拒绝非整块消息后清空当前目标，并能以原代密钥重新处理合法消息。
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public void InvalidBlockClearsOnlyItsSliceAndDoesNotPoisonFollowingFrames(bool receiving)
    {
        var policy = UaRsaSecurityPolicies.Basic256Sha256;
        var material = RandomNumberGenerator.GetBytes(policy.KeyMaterialLength);
        using var keys = new UaSymmetricKeys(material.ToArray(), policy, MessageSecurityMode.SignAndEncrypt, receiving);
        var invalid = Enumerable.Repeat(Guard, policy.BlockLength + 1).ToArray();
        Assert.Throws<ArgumentOutOfRangeException>(() => keys.TransformCbc(invalid.AsMemory(1, policy.BlockLength - 1)));
        Assert.That(invalid.AsSpan(1, policy.BlockLength - 1).IndexOfAnyExcept((byte)0), Is.EqualTo(-1));
        Assert.That(invalid[0], Is.EqualTo(Guard));
        Assert.That(invalid[^1], Is.EqualTo(Guard));
        using var reference = Aes.Create();
        reference.SetKey(material.AsSpan(policy.SignatureKeyLength, policy.EncryptionKeyLength));
        var iv = material.AsSpan(policy.SignatureKeyLength + policy.EncryptionKeyLength, policy.InitializationVectorLength);
        var plain = RandomNumberGenerator.GetBytes(policy.BlockLength * 3);
        var encrypted = reference.EncryptCbc(plain, iv, PaddingMode.None);
        var next = (receiving ? encrypted : plain).ToArray();
        keys.TransformCbc(next);
        Assert.That(next, Is.EqualTo(receiving ? plain : encrypted));
        Assert.That(keys.Material, Is.EqualTo(material));
    }

    /// <summary>
    /// 退场清除完整派生材料，重复释放安全且迟到转换不能重新创建密码资源。
    /// </summary>
    [Test]
    public void DisposalClearsSecretsAndRejectsLateTransforms()
    {
        var policy = UaRsaSecurityPolicies.Basic256Sha256;
        var material = RandomNumberGenerator.GetBytes(policy.KeyMaterialLength);
        using var keys = new UaSymmetricKeys(material, policy, MessageSecurityMode.SignAndEncrypt, false);
        var data = RandomNumberGenerator.GetBytes(policy.BlockLength);
        keys.TransformCbc(data);
        keys.Dispose();
        keys.Dispose();
        Assert.That(material, Is.All.Zero);
        var before = data.ToArray();
        Assert.Throws<ObjectDisposedException>(() => keys.TransformCbc(data));
        Assert.That(data, Is.EqualTo(before));
    }
}
