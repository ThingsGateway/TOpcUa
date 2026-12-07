using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;
using TGateway.OpcUa.Verification;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 完整独立消息向量验证保护与 UASC 状态的组合，往返仅用于后继状态和所有权检查。
/// </summary>
public sealed class SecureChunkTests
{
    /// <summary>
    /// 四种独立线上消息覆盖双方向派生材料、两种模式及 CLO 的完整签名范围。
    /// </summary>
    [TestCase("signClient", true, MessageSecurityMode.Sign, TestName = "SecureChunk_GoldenClientSign")]
    [TestCase("encryptClient", true, MessageSecurityMode.SignAndEncrypt, TestName = "SecureChunk_GoldenClientEncrypt")]
    [TestCase("signServerClose", false, MessageSecurityMode.Sign, TestName = "SecureChunk_GoldenServerClose")]
    [TestCase("encryptServer", false, MessageSecurityMode.SignAndEncrypt, TestName = "SecureChunk_GoldenServerEncrypt")]
    public void SymmetricChunksMatchIndependentWireBytes(string vector, bool isClient, MessageSecurityMode mode)
    {
        using var fixture = new SecureChunkFixture();
        var sender = fixture.Create(isClient, mode);
        var receiver = fixture.Create(!isClient, mode);
        var golden = fixture.Bytes(vector, "frame");
        var body = fixture.Bytes(vector, "body");
        var header = UaTcpHeader.Read(golden, int.MaxValue);
        var encoded = sender.EncodeChunk(header.Type, header.Chunk, fixture.Data.GetProperty("requestId").GetUInt32(), body);
        Assert.That(encoded, Is.EqualTo(golden));
        var received = receiver.DecodeChunk(new UaTcpMessage(header, golden));
        Assert.That(received.Body!.Value.ToArray(), Is.EqualTo(body));
        Assert.That(received.ChannelId, Is.EqualTo(fixture.Data.GetProperty("channelId").GetUInt32()));
        Assert.That(received.RequestId, Is.EqualTo(fixture.Data.GetProperty("requestId").GetUInt32()));
        Assert.That(received.Abort, Is.Null);
        Assert.That(golden, Is.EqualTo(fixture.Bytes(vector, "frame")));
    }

    /// <summary>
    /// 受保护分块仍使用独占结果，传入临时缓冲不会改变黄金字节或覆盖既有签名及密文。
    /// </summary>
    [TestCase("signClient", true, MessageSecurityMode.Sign, TestName = "SecureBuffer_GoldenClientSign")]
    [TestCase("encryptClient", true, MessageSecurityMode.SignAndEncrypt, TestName = "SecureBuffer_GoldenClientEncrypt")]
    [TestCase("signServerClose", false, MessageSecurityMode.Sign, TestName = "SecureBuffer_GoldenServerClose")]
    [TestCase("encryptServer", false, MessageSecurityMode.SignAndEncrypt, TestName = "SecureBuffer_GoldenServerEncrypt")]
    public void ProtectedChunksPreserveOwnedGoldenBytesWithScratchBuffer(string vector, bool isClient, MessageSecurityMode mode)
    {
        using var fixture = new SecureChunkFixture();
        var sender = fixture.Create(isClient, mode);
        try
        {
            var golden = fixture.Bytes(vector, "frame");
            var header = UaTcpHeader.Read(golden, int.MaxValue);
            ReadOnlyMemory<byte> encoded;
            using (var buffer = UaMessageEncoding.CreateBuffer())
            {
                encoded = sender.EncodeChunk(header.Type, header.Chunk, fixture.Data.GetProperty("requestId").GetUInt32(), fixture.Bytes(vector, "body"), buffer);
                Assert.That(encoded.ToArray(), Is.EqualTo(golden));
                sender.EncodeChunk(header.Type, header.Chunk, fixture.Data.GetProperty("requestId").GetUInt32(), new byte[] { 7 }, buffer);
                buffer.TotalMemory.Span.Fill(99);
            }
            Assert.That(encoded.ToArray(), Is.EqualTo(golden));
        }
        finally
        {
            sender.Clear();
        }
    }

    /// <summary>
    /// 借用输出必须与独立黄金帧一致，正文先移动再写安全头，发送者持有缓冲直至消费结束。
    /// </summary>
    [TestCase("signClient", true, MessageSecurityMode.Sign)]
    [TestCase("encryptClient", true, MessageSecurityMode.SignAndEncrypt)]
    [TestCase("signServerClose", false, MessageSecurityMode.Sign)]
    [TestCase("encryptServer", false, MessageSecurityMode.SignAndEncrypt)]
    public void BorrowedProtectedChunksMatchIndependentWireBytes(string vector, bool isClient, MessageSecurityMode mode)
    {
        using var fixture = new SecureChunkFixture();
        var sender = fixture.Create(isClient, mode);
        var golden = fixture.Bytes(vector, "frame");
        var header = UaTcpHeader.Read(golden, int.MaxValue);
        using var buffer = UaMessageEncoding.CreateBuffer();
        var frame = sender.EncodeBorrowedChunk(header.Type, header.Chunk, fixture.Data.GetProperty("requestId").GetUInt32(),
            fixture.Bytes(vector, "body"), buffer);
        Assert.That(frame.ToArray(), Is.EqualTo(golden));
        Assert.That(frame.Span.Overlaps(buffer.TotalMemory.Span, out var offset), Is.True);
        Assert.That(offset, Is.Zero);
        Assert.That(buffer.Length, Is.EqualTo(golden.Length));
    }

    /// <summary>
    /// 双方向和三种现代RSA计划都经过同一原位封装入口，长度跨越租赁容量及CBC填充边界。
    /// </summary>
    public static IEnumerable<TestCaseData> BufferedRsaPolicies()
    {
        foreach (var uri in new[] { UaSecurityPolicies.Basic256Sha256, UaSecurityPolicies.Aes128_Sha256_RsaOaep,
            UaSecurityPolicies.Aes256_Sha256_RsaPss })
            foreach (var mode in new[] { MessageSecurityMode.Sign, MessageSecurityMode.SignAndEncrypt })
                foreach (var client in new[] { true, false })
                    yield return new TestCaseData(uri, mode, client).SetName("ProtectedSingleBuffer_"
                        + uri[(uri.IndexOf('#') + 1)..] + "_" + mode + (client ? "_Client" : "_Server"));
    }

    /// <summary>
    /// 原位缓冲扩容后重新取得正文视图，输出与独占入口一致且后继解码不受缓冲覆盖影响。
    /// </summary>
    [TestCaseSource(nameof(BufferedRsaPolicies))]
    public void ProtectedSingleChunkPreservesBodyAcrossGrowth(string uri, MessageSecurityMode mode, bool isClient)
    {
        using var fixture = new SecureChunkFixture();
        var policy = UaRsaSecurityPolicy.Resolve(uri);
        var sender = fixture.Create(isClient, mode, policy: policy);
        var ownedSender = fixture.Create(isClient, mode, policy: policy);
        var receiver = fixture.Create(!isClient, mode, policy: policy);
        const uint requestId = 17;
        const byte marker = 71;
        foreach (var length in new[] { 0, 1, 7, 15, 16, 17, 976, 1024, 2049 })
        {
            var body = new byte[length];
            body.AsSpan().Fill(marker);
            using var buffer = UaMessageEncoding.CreateBuffer();
            buffer.Write(body);
            var frame = sender.EncodeSingleChunk(UaTcpMessageType.Message, requestId, buffer);
            var owned = ownedSender.EncodeChunk(UaTcpMessageType.Message, (byte)'F', requestId, body);
            Assert.That(frame.ToArray(), Is.EqualTo(owned));
            Assert.That(frame.Span.Overlaps(buffer.TotalMemory.Span, out var offset), Is.True);
            Assert.That(offset, Is.Zero);
            Assert.That(buffer.Length, Is.EqualTo(frame.Length));
            Assert.That(buffer.Position, Is.EqualTo(frame.Length));
            var received = receiver.DecodeChunk(new UaTcpMessage(UaTcpHeader.Read(frame.Span, int.MaxValue), frame));
            Assert.That(received.Body!.Value.ToArray(), Is.EqualTo(body));
        }
    }

    /// <summary>
    /// 长续块与短终块复用同一发送缓冲，重组正文、有效帧长与连续序号保持正确。
    /// </summary>
    [TestCase(MessageSecurityMode.Sign)]
    [TestCase(MessageSecurityMode.SignAndEncrypt)]
    public void ProtectedBorrowedChunksGrowAndShrinkWithoutTrailingBytes(MessageSecurityMode mode)
    {
        using var fixture = new SecureChunkFixture();
        var sender = fixture.Create(true, mode);
        var receiver = fixture.Create(false, mode);
        using var buffer = UaMessageEncoding.CreateBuffer();
        const uint requestId = 23;
        var prefix = new byte[2048];
        prefix.AsSpan().Fill(42);
        var first = sender.EncodeBorrowedChunk(UaTcpMessageType.Message, (byte)'C', requestId, prefix, buffer);
        Assert.That(receiver.DecodeChunk(new UaTcpMessage(UaTcpHeader.Read(first.Span, int.MaxValue), first)).Body, Is.Null);
        var suffix = new byte[] { 11, 22 };
        var final = sender.EncodeBorrowedChunk(UaTcpMessageType.Message, (byte)'F', requestId, suffix, buffer);
        Assert.That(final.Length, Is.LessThan(first.Length));
        Assert.That(buffer.Length, Is.EqualTo(final.Length));
        var received = receiver.DecodeChunk(new UaTcpMessage(UaTcpHeader.Read(final.Span, int.MaxValue), final));
        var expected = new byte[prefix.Length + suffix.Length];
        prefix.CopyTo(expected, 0);
        suffix.CopyTo(expected, prefix.Length);
        Assert.That(received.Body!.Value.ToArray(), Is.EqualTo(expected));
    }

    /// <summary>
    /// OPN 两种模式均加密；不同签名与接收密钥长度、404 字节扩展填充通过独立明文和签名比较。
    /// </summary>
    [TestCase("openClient", true, MessageSecurityMode.Sign, TestName = "SecureOpen_ClientSign")]
    [TestCase("openClient", true, MessageSecurityMode.SignAndEncrypt, TestName = "SecureOpen_ClientEncrypt")]
    [TestCase("openServer", false, MessageSecurityMode.Sign, TestName = "SecureOpen_ServerSign")]
    [TestCase("openServer", false, MessageSecurityMode.SignAndEncrypt, TestName = "SecureOpen_ServerEncrypt")]
    public void OpenChunksMatchIndependentPlaintextAndSignature(string vector, bool isClient, MessageSecurityMode mode)
    {
        using var fixture = new SecureChunkFixture();
        var sender = fixture.Create(isClient, mode, false);
        var receiver = fixture.Create(!isClient, mode, false);
        if (isClient)
        {
            sender.ChannelId = 0;
            receiver.ChannelId = 0;
        }
        var body = fixture.Bytes(vector, "body");
        var encoded = sender.EncodeChunk(UaTcpMessageType.Open, (byte)'F', fixture.Data.GetProperty("requestId").GetUInt32(), body);
        var headerLength = fixture.Data.GetProperty(vector).GetProperty("headerLength").GetInt32();
        Assert.That(encoded[..headerLength], Is.EqualTo(fixture.Bytes(vector, "frame")[..headerLength]));
        Assert.That(fixture.DecodeOpenWithBcl(encoded, isClient, vector), Is.EqualTo(fixture.Bytes(vector, "plaintext")));
        var decoded = receiver.DecodeChunk(Frame(fixture.Bytes(vector, "frame")));
        Assert.That(decoded.Body!.Value.ToArray(), Is.EqualTo(body));
        fixture.InstallKeys(sender, isClient);
        fixture.InstallKeys(receiver, !isClient);
        sender.ChannelId = receiver.ChannelId = fixture.Data.GetProperty("channelId").GetUInt32();
        Assert.That(receiver.DecodeChunk(Frame(sender.EncodeChunk(UaTcpMessageType.Message, (byte)'F', 2, new byte[] { 9 }))).Body!.Value.ToArray(), Is.EqualTo(new byte[] { 9 }));
        Assert.That(decoded.Body.Value.ToArray(), Is.EqualTo(body));
    }

    /// <summary>
    /// 最后合法正文可真实编码并认证，增加一个字节在发送前拒绝且不消耗下一序号。
    /// </summary>
    [TestCase(true, MessageSecurityMode.Sign, UaTcpMessageType.Message, 73, TestName = "SecureCapacity_Sign")]
    [TestCase(true, MessageSecurityMode.SignAndEncrypt, UaTcpMessageType.Message, 64, TestName = "SecureCapacity_Encrypt")]
    [TestCase(true, MessageSecurityMode.Sign, UaTcpMessageType.Open, 1866, TestName = "SecureCapacity_OpenTo4096")]
    [TestCase(false, MessageSecurityMode.SignAndEncrypt, UaTcpMessageType.Open, 2121, TestName = "SecureCapacity_OpenTo2048")]
    public void CapacityMatchesTheFinalProtectedFrame(bool isClient, MessageSecurityMode mode, UaTcpMessageType type, int buffer)
    {
        using var fixture = new SecureChunkFixture();
        var sender = fixture.Create(isClient, mode);
        var receiver = fixture.Create(!isClient, mode);
        sender.SendChunkLength = buffer;
        var capacity = sender.PayloadCapacity(type);
        var body = Enumerable.Range(0, capacity).Select(value => (byte)value).ToArray();
        var error = Assert.Throws<UaException>(() => sender.EncodeChunk(type, (byte)'F', 1, new byte[capacity + 1]));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadTcpMessageTooLarge));
        var wire = sender.EncodeChunk(type, (byte)'F', 1, body);
        Assert.That(wire.Length, Is.EqualTo(buffer));
        Assert.That(receiver.DecodeChunk(Frame(wire)).Body!.Value.ToArray(), Is.EqualTo(body));
        Assert.That(() => receiver.DecodeChunk(Frame(wire)), Throws.TypeOf<UaException>());
    }

    /// <summary>
    /// 极小及负缓冲只进行容量计算；最大整数结果不溢出、不分配虚拟帧。
    /// </summary>
    [TestCase(MessageSecurityMode.Sign, UaTcpMessageType.Message, TestName = "SecureCapacityLimits_Sign")]
    [TestCase(MessageSecurityMode.SignAndEncrypt, UaTcpMessageType.Message, TestName = "SecureCapacityLimits_Encrypt")]
    [TestCase(MessageSecurityMode.Sign, UaTcpMessageType.Open, TestName = "SecureCapacityLimits_Open")]
    public void CapacityRejectsInvalidIntegerPartitions(MessageSecurityMode mode, UaTcpMessageType type)
    {
        using var fixture = new SecureChunkFixture();
        var sender = fixture.Create(true, mode);
        foreach (var buffer in new[] { int.MinValue, -1, 0, 23 })
        {
            sender.SendChunkLength = buffer;
            var error = Assert.Throws<UaException>(() => sender.PayloadCapacity(type));
            Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadTcpMessageTooLarge));
        }
        sender.SendChunkLength = int.MaxValue;
        Assert.That(sender.PayloadCapacity(type), Is.InRange(1, int.MaxValue - 24));
    }

    /// <summary>
    /// 序列、请求号、正文及 MAC 都属于认证范围，每个失败后原始首块仍可成功且输入未被改写。
    /// </summary>
    [TestCase(16, TestName = "SecureTamper_Sequence")]
    [TestCase(20, TestName = "SecureTamper_Request")]
    [TestCase(24, TestName = "SecureTamper_Body")]
    [TestCase(388, TestName = "SecureTamper_Mac")]
    public void SignedTamperingDoesNotCommitState(int offset)
    {
        using var fixture = new SecureChunkFixture();
        var receiver = fixture.Create(false, MessageSecurityMode.Sign);
        var bad = fixture.Bytes("signClient", "frame");
        bad[offset] ^= 1;
        var copy = bad.ToArray();
        var error = Assert.Throws<UaException>(() => receiver.DecodeChunk(Frame(bad)));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecurityChecksFailed));
        Assert.That(bad, Is.EqualTo(copy));
        Assert.That(receiver.DecodeChunk(Frame(fixture.Bytes("signClient", "frame"))).Body!.Value.ToArray(), Is.EqualTo(fixture.Bytes("signClient", "body")));
    }

    /// <summary>
    /// 密文篡改、非整块截断及重新签名但填充错误各走真实认证路径，不消耗有效消息序号。
    /// </summary>
    [TestCase("ciphertext", TestName = "SecureReject_ChangedCiphertext")]
    [TestCase("truncated", TestName = "SecureReject_TruncatedCiphertext")]
    [TestCase("padding", TestName = "SecureReject_AuthenticatedBadPadding")]
    public void EncryptedFailurePreservesInputAndNextSequence(string mutation)
    {
        using var fixture = new SecureChunkFixture();
        var receiver = fixture.Create(false, MessageSecurityMode.SignAndEncrypt);
        var bad = fixture.Bytes(mutation == "padding" ? "badSymmetricPadding" : "encryptClient", "frame");
        if (mutation == "ciphertext")
        {
            bad[^1] ^= 1;
        }
        else if (mutation == "truncated")
        {
            Array.Resize(ref bad, bad.Length - 1);
            new UaTcpHeader(UaTcpMessageType.Message, (byte)'F', bad.Length).Write(bad);
        }
        var copy = bad.ToArray();
        var error = Assert.Throws<UaException>(() => receiver.DecodeChunk(Frame(bad)));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecurityChecksFailed));
        Assert.That(bad, Is.EqualTo(copy));
        Assert.That(receiver.DecodeChunk(Frame(fixture.Bytes("encryptClient", "frame"))).Body!.Value.ToArray(), Is.EqualTo(fixture.Bytes("encryptClient", "body")));
    }

    /// <summary>
    /// 非对称安全头的每个身份字段和真实密文均独立拒绝；合法签名不能掩盖重复填充字节错误。
    /// </summary>
    [TestCase("policy", TestName = "SecureOpenReject_Policy")]
    [TestCase("certificate", TestName = "SecureOpenReject_PeerCertificate")]
    [TestCase("thumbprint", TestName = "SecureOpenReject_ReceiverThumbprint")]
    [TestCase("ciphertext", TestName = "SecureOpenReject_Ciphertext")]
    [TestCase("truncated", TestName = "SecureOpenReject_TruncatedBlock")]
    [TestCase("padding", TestName = "SecureOpenReject_AuthenticatedBadPadding")]
    public void OpenFailuresDoNotCommitSequence(string mutation)
    {
        using var fixture = new SecureChunkFixture();
        var receiver = fixture.Create(false, MessageSecurityMode.SignAndEncrypt, false);
        receiver.ChannelId = 0;
        var bad = fixture.Bytes(mutation == "padding" ? "badOpenPadding" : "openClient", "frame");
        var headerLength = fixture.Data.GetProperty("openClient").GetProperty("headerLength").GetInt32();
        if (mutation == "truncated")
        {
            Array.Resize(ref bad, bad.Length - 1);
            new UaTcpHeader(UaTcpMessageType.Open, (byte)'F', bad.Length).Write(bad);
        }
        else if (mutation != "padding")
        {
            var offset = mutation switch { "policy" => 16, "certificate" => 16 + UaSecurityPolicies.Basic256Sha256.Length + sizeof(int), "thumbprint" => headerLength - 1, _ => bad.Length - 1 };
            bad[offset] ^= 1;
        }
        var copy = bad.ToArray();
        var error = Assert.Throws<UaException>(() => receiver.DecodeChunk(Frame(bad)));
        Assert.That(error!.StatusCode, Is.EqualTo(mutation == "policy" ? UaStatusCodes.BadSecurityPolicyRejected : UaStatusCodes.BadSecurityChecksFailed));
        Assert.That(bad, Is.EqualTo(copy));
        Assert.That(receiver.DecodeChunk(Frame(fixture.Bytes("openClient", "frame"))).Body!.Value.ToArray(), Is.EqualTo(fixture.Bytes("openClient", "body")));
    }

    /// <summary>
    /// 明文通道号与 Token 先匹配所选通道，失败不会让合法首序号失效。
    /// </summary>
    [TestCase(8, UaStatusCodes.BadSecureChannelIdInvalid, TestName = "SecureReject_Channel")]
    [TestCase(12, UaStatusCodes.BadSecureChannelTokenUnknown, TestName = "SecureReject_Token")]
    public void WrongChannelOrTokenIsRejectedBeforeDelivery(int offset, uint status)
    {
        using var fixture = new SecureChunkFixture();
        var receiver = fixture.Create(false, MessageSecurityMode.SignAndEncrypt);
        var bad = fixture.Bytes("encryptClient", "frame");
        bad[offset] ^= 1;
        Assert.That(Assert.Throws<UaException>(() => receiver.DecodeChunk(Frame(bad)))!.StatusCode, Is.EqualTo(status));
        Assert.That(receiver.DecodeChunk(Frame(fixture.Bytes("encryptClient", "frame"))).Body!.Value.ToArray(), Is.EqualTo(fixture.Bytes("encryptClient", "body")));
    }

    /// <summary>
    /// 交错重组、失败认证及完整 Abort 共享一条接收提交链，旧完成快照不受清理影响。
    /// </summary>
    [TestCase(MessageSecurityMode.Sign, TestName = "SecureReassembly_Sign")]
    [TestCase(MessageSecurityMode.SignAndEncrypt, TestName = "SecureReassembly_Encrypt")]
    public void ReassemblyAndAbortPreserveAuthenticatedState(MessageSecurityMode mode)
    {
        using var fixture = new SecureChunkFixture();
        var sender = fixture.Create(true, mode);
        var receiver = fixture.Create(false, mode);
        Assert.That(receiver.DecodeChunk(Frame(sender.EncodeChunk(UaTcpMessageType.Message, (byte)'C', 1, new byte[] { 1, 2 }))).Body, Is.Null);
        Assert.That(receiver.DecodeChunk(Frame(sender.EncodeChunk(UaTcpMessageType.Message, (byte)'C', 2, new byte[] { 7 }))).Body, Is.Null);
        var final = sender.EncodeChunk(UaTcpMessageType.Message, (byte)'F', 1, new byte[] { 3, 4 });
        var bad = final.ToArray();
        bad[^1] ^= 1;
        Assert.That(() => receiver.DecodeChunk(Frame(bad)), Throws.TypeOf<UaException>());
        var snapshot = receiver.DecodeChunk(Frame(final)).Body!.Value;
        Assert.That(snapshot.ToArray(), Is.EqualTo(new byte[] { 1, 2, 3, 4 }));
        var abortBody = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(abortBody);
        writer.WriteUInt32(UaStatusCodes.BadRequestCancelledByClient);
        writer.WriteString(null);
        var aborted = receiver.DecodeChunk(Frame(sender.EncodeChunk(UaTcpMessageType.Message, (byte)'A', 2, abortBody.WrittenSpan)));
        Assert.That(aborted.Abort!.StatusCode, Is.EqualTo(UaStatusCodes.BadRequestCancelledByClient));
        Assert.That(receiver.DecodeChunk(Frame(sender.EncodeChunk(UaTcpMessageType.Message, (byte)'F', 2, new byte[] { 8 }))).Body!.Value.ToArray(), Is.EqualTo(new byte[] { 8 }));
        receiver.Clear();
        Assert.That(snapshot.ToArray(), Is.EqualTo(new byte[] { 1, 2, 3, 4 }));
    }

    /// <summary>
    /// 原生 CBC 填充在空、单字节以及相邻块边界均保留精确正文，结果不引用发送方输入。
    /// </summary>
    [TestCase(0)]
    [TestCase(1)]
    [TestCase(7)]
    [TestCase(8)]
    [TestCase(23)]
    [TestCase(24)]
    [TestCase(25)]
    public void SymmetricPaddingBoundariesPreserveBodyOwnership(int length)
    {
        using var fixture = new SecureChunkFixture();
        var sender = fixture.Create(true, MessageSecurityMode.SignAndEncrypt);
        var receiver = fixture.Create(false, MessageSecurityMode.SignAndEncrypt);
        var body = Enumerable.Repeat((byte)42, length).ToArray();
        var wire = sender.EncodeChunk(UaTcpMessageType.Message, (byte)'F', 1, body);
        Array.Fill(body, (byte)9);
        var result = receiver.DecodeChunk(Frame(wire)).Body!.Value;
        receiver.Clear();
        Assert.That(result.ToArray(), Is.EqualTo(Enumerable.Repeat((byte)42, length).ToArray()));
    }

    /// <summary>
    /// 无密钥拒绝、失败替换保留旧材料，成功替换使用新 nonce 而不污染原输入。
    /// </summary>
    [Test]
    public void KeyInstallationIsAtomicAndRequiredForSymmetricMessages()
    {
        using var fixture = new SecureChunkFixture();
        var sender = fixture.Create(true, MessageSecurityMode.SignAndEncrypt, false);
        var receiver = fixture.Create(false, MessageSecurityMode.SignAndEncrypt, false);
        Assert.That(Assert.Throws<UaException>(() => sender.EncodeChunk(UaTcpMessageType.Message, (byte)'F', 1, new byte[] { 1 }))!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecureChannelTokenUnknown));
        Assert.That(Assert.Throws<UaException>(() => receiver.DecodeChunk(Frame(fixture.Bytes("encryptClient", "frame"))))!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecureChannelTokenUnknown));
        fixture.InstallKeys(sender, true);
        fixture.InstallKeys(receiver, false);
        Assert.That(() => fixture.CreateNone().InstallKeys(new byte[32], new byte[32], true), Throws.InvalidOperationException);
        Assert.That(() => sender.InstallKeys(new byte[31], new byte[32], true), Throws.ArgumentException);
        Assert.That(receiver.DecodeChunk(Frame(sender.EncodeChunk(UaTcpMessageType.Message, (byte)'F', 1, new byte[] { 1 }))).Body!.Value.ToArray(), Is.EqualTo(new byte[] { 1 }));
        var clientNonce = SecurityVectors.Hex(fixture.Data, "clientNonce");
        var serverNonce = SecurityVectors.Hex(fixture.Data, "serverNonce");
        clientNonce[0] ^= 1;
        sender.InstallKeys(clientNonce, serverNonce, true);
        receiver.InstallKeys(clientNonce, serverNonce, false);
        Array.Clear(clientNonce);
        Array.Clear(serverNonce);
        Assert.That(receiver.DecodeChunk(Frame(sender.EncodeChunk(UaTcpMessageType.Message, (byte)'F', 2, new byte[] { 2 }))).Body!.Value.ToArray(), Is.EqualTo(new byte[] { 2 }));
    }

    /// <summary>
    /// 身份选择不接受 None 或没有私钥的本地证书；配置失败后原证书仍可建立正常保护。
    /// </summary>
    [Test]
    public void InvalidIdentityConfigurationDoesNotTakeCertificateOwnership()
    {
        using var fixture = new SecureChunkFixture();
        Assert.That(() => new UaRsaSha256Protection(MessageSecurityMode.None, fixture.Certificate(true), fixture.Certificate(false)), Throws.TypeOf<ArgumentOutOfRangeException>());
        using var publicOnly = X509CertificateLoader.LoadCertificate(fixture.Certificate(true).RawData);
        Assert.That(() => new UaRsaSha256Protection(MessageSecurityMode.Sign, publicOnly, fixture.Certificate(false)), Throws.ArgumentException);
        using var valid = new UaRsaSha256Protection(MessageSecurityMode.Sign, fixture.Certificate(true), fixture.Certificate(false));
        Assert.That(valid.PayloadCapacity(UaTcpMessageType.Message, 8192), Is.EqualTo(8192 - 56));
    }

    /// <summary>
    /// 清理不回退到 None，完整单块结果仍由消费者持有；重复清理安全且后续密钥安装被拒绝。
    /// </summary>
    [Test]
    public void ClearedProtectedConversationCannotBeReused()
    {
        using var fixture = new SecureChunkFixture();
        var sender = fixture.Create(true, MessageSecurityMode.SignAndEncrypt);
        var receiver = fixture.Create(false, MessageSecurityMode.SignAndEncrypt);
        var snapshot = receiver.DecodeChunk(Frame(fixture.Bytes("encryptClient", "frame"))).Body!.Value;
        sender.Clear();
        sender.Clear();
        receiver.Clear();
        Assert.That(() => sender.EncodeChunk(UaTcpMessageType.Message, (byte)'F', 1, new byte[] { 1 }), Throws.TypeOf<ObjectDisposedException>());
        Assert.That(() => fixture.InstallKeys(receiver, false), Throws.TypeOf<ObjectDisposedException>());
        Assert.That(snapshot.ToArray(), Is.EqualTo(fixture.Bytes("encryptClient", "body")));
    }

    /// <summary>
    /// 已认证但正文不完整的 Abort 与错误消息种类仍不能提交状态，后继同序号保留已有前缀。
    /// </summary>
    [TestCase(MessageSecurityMode.Sign, TestName = "SecureMalformedAbort_Sign")]
    [TestCase(MessageSecurityMode.SignAndEncrypt, TestName = "SecureMalformedAbort_Encrypt")]
    public void AuthenticatedMalformedAbortPreservesPendingState(MessageSecurityMode mode)
    {
        using var fixture = new SecureChunkFixture();
        var sender = fixture.Create(true, mode);
        var receiver = fixture.Create(false, mode);
        receiver.DecodeChunk(Frame(sender.EncodeChunk(UaTcpMessageType.Message, (byte)'C', 1, new byte[] { 1 })));
        var invalid = sender.EncodeChunk(UaTcpMessageType.Message, (byte)'A', 1, BitConverter.GetBytes(UaStatusCodes.BadRequestCancelledByClient));
        Assert.That(Assert.Throws<UaException>(() => receiver.DecodeChunk(Frame(invalid)))!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecurityChecksFailed));
        var recovery = fixture.Create(true, mode);
        recovery.EncodeChunk(UaTcpMessageType.Message, (byte)'F', 9, new byte[] { 9 });
        var final = recovery.EncodeChunk(UaTcpMessageType.Message, (byte)'F', 1, new byte[] { 2 });
        Assert.That(receiver.DecodeChunk(Frame(final)).Body!.Value.ToArray(), Is.EqualTo(new byte[] { 1, 2 }));
    }

    /// <summary>
    /// OPN 继续块、中止和非 UASC 消息必须在发送或接收前拒绝，不能消耗有效首块。
    /// </summary>
    [Test]
    public void InvalidSecureMessageKindsPreserveState()
    {
        using var fixture = new SecureChunkFixture();
        var sender = fixture.Create(true, MessageSecurityMode.Sign);
        var receiver = fixture.Create(false, MessageSecurityMode.Sign);
        foreach (var chunk in new[] { (byte)'C', (byte)'A' })
        {
            Assert.That(() => sender.EncodeChunk(UaTcpMessageType.Open, chunk, 1, Array.Empty<byte>()), Throws.TypeOf<UaException>());
        }
        Assert.That(() => sender.EncodeChunk(UaTcpMessageType.Hello, (byte)'F', 1, Array.Empty<byte>()), Throws.TypeOf<UaException>());
        var open = fixture.Bytes("openClient", "frame");
        open[3] = (byte)'C';
        Assert.That(() => receiver.DecodeChunk(Frame(open)), Throws.TypeOf<UaException>());
        Assert.That(receiver.DecodeChunk(Frame(sender.EncodeChunk(UaTcpMessageType.Message, (byte)'F', 1, new byte[] { 1 }))).Body!.Value.ToArray(), Is.EqualTo(new byte[] { 1 }));
    }

    /// <summary>
    /// 非对称变长头的空值、超大和截断长度均通过协议错误退出，避免范围异常泄漏及序号提交。
    /// </summary>
    [TestCase(-1, TestName = "SecureOpenLength_NullPolicy")]
    [TestCase(int.MinValue, TestName = "SecureOpenLength_NegativePolicy")]
    [TestCase(int.MaxValue, TestName = "SecureOpenLength_OversizedPolicy")]
    public void MalformedAsymmetricHeaderLengthsRecover(int declaredLength)
    {
        using var fixture = new SecureChunkFixture();
        var receiver = fixture.Create(false, MessageSecurityMode.Sign, false);
        receiver.ChannelId = 0;
        var invalid = fixture.Bytes("openClient", "frame");
        BinaryPrimitives.WriteInt32LittleEndian(invalid.AsSpan(12), declaredLength);
        var error = Assert.Throws<UaException>(() => receiver.DecodeChunk(Frame(invalid)));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecurityChecksFailed));
        Assert.That(receiver.DecodeChunk(Frame(fixture.Bytes("openClient", "frame"))).Body!.Value.ToArray(), Is.EqualTo(fixture.Bytes("openClient", "body")));
    }

    /// <summary>
    /// 两个方向并发处理相同实例，保持各自连续序号；清理等待已进入的操作退出而不销毁其它实例。
    /// </summary>
    [Test]
    public async Task DuplexMessagesAndConcurrentClearKeepInstanceIsolation()
    {
        using var fixture = new SecureChunkFixture();
        var client = fixture.Create(true, MessageSecurityMode.SignAndEncrypt);
        var server = fixture.Create(false, MessageSecurityMode.SignAndEncrypt);
        using var start = new Barrier(2);
        var outbound = Task.Run(() => Transfer(client, server, start));
        var inbound = Task.Run(() => Transfer(server, client, start));
        await Task.WhenAll(outbound, inbound).WaitAsync(TimeSpan.FromSeconds(10));
        using var clearStart = new Barrier(2);
        var sending = Task.Run(() =>
        {
            Assert.That(clearStart.SignalAndWait(TimeSpan.FromSeconds(5)), Is.True);
            for (var index = 0; index < 128; index++)
            {
                try
                {
                    client.EncodeChunk(UaTcpMessageType.Message, (byte)'F', 1, new byte[] { 1 });
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
            }
        });
        var clearing = Task.Run(() =>
        {
            Assert.That(clearStart.SignalAndWait(TimeSpan.FromSeconds(5)), Is.True);
            client.Clear();
        });
        await Task.WhenAll(sending, clearing).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(() => fixture.InstallKeys(client, true), Throws.TypeOf<ObjectDisposedException>());
        var independent = fixture.Create(true, MessageSecurityMode.SignAndEncrypt);
        var peer = fixture.Create(false, MessageSecurityMode.SignAndEncrypt);
        Assert.That(peer.DecodeChunk(Frame(independent.EncodeChunk(UaTcpMessageType.Message, (byte)'F', 1, new byte[] { 7 }))).Body!.Value.ToArray(), Is.EqualTo(new byte[] { 7 }));
    }

    /// <summary>
    /// 并发方向只通过正常业务入口发送并核对每个结果，不依赖日志或内部序号读写安排执行。
    /// </summary>
    private static void Transfer(UaSecureConversation sender, UaSecureConversation receiver, Barrier start)
    {
        Assert.That(start.SignalAndWait(TimeSpan.FromSeconds(5)), Is.True);
        for (uint request = 1; request <= 64; request++)
        {
            var body = BitConverter.GetBytes(request);
            var received = receiver.DecodeChunk(Frame(sender.EncodeChunk(UaTcpMessageType.Message, (byte)'F', request, body)));
            Assert.That(received.RequestId, Is.EqualTo(request));
            Assert.That(received.Body!.Value.ToArray(), Is.EqualTo(body));
        }
    }

    /// <summary>
    /// 独立读取实际 TCP 头，不从待测输出假设长度或分块类型。
    /// </summary>
    private static UaTcpMessage Frame(byte[] wire)
    {
        return new UaTcpMessage(UaTcpHeader.Read(wire, int.MaxValue), wire);
    }
}
