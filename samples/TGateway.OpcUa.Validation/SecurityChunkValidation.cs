using System;
using System.Linq;

using TGateway.OpcUa.Protocol;
using TGateway.OpcUa.Verification;

namespace TGateway.OpcUa.Validation;

/// <summary>
/// JIT 与原生可执行文件实际执行内部消息保护，独立向量不表示已经开放安全网络端点。
/// </summary>
internal static class SecurityChunkValidation
{
    /// <summary>
    /// 完整消息黄金值、BCL 独立 OPN 验证及失败后恢复共同检查裁剪和原生密码路径。
    /// </summary>
    internal static void Verify()
    {
        using var fixture = new SecureChunkFixture();
        VerifySymmetric(fixture, "signClient", true, MessageSecurityMode.Sign);
        VerifySymmetric(fixture, "encryptClient", true, MessageSecurityMode.SignAndEncrypt);
        VerifySymmetric(fixture, "signServerClose", false, MessageSecurityMode.Sign);
        VerifySymmetric(fixture, "encryptServer", false, MessageSecurityMode.SignAndEncrypt);
        foreach (var mode in new[] { MessageSecurityMode.Sign, MessageSecurityMode.SignAndEncrypt })
        {
            VerifyOpen(fixture, "openClient", true, mode);
            VerifyOpen(fixture, "openServer", false, mode);
            VerifyReassembly(fixture, mode);
        }
        var encrypted = fixture.Create(false, MessageSecurityMode.SignAndEncrypt);
        Reject(encrypted, fixture.Bytes("badSymmetricPadding", "frame"));
        Require(encrypted.DecodeChunk(Frame(fixture.Bytes("encryptClient", "frame"))).Body!.Value.Span,
            fixture.Bytes("encryptClient", "body"));
        var opened = fixture.Create(false, MessageSecurityMode.Sign, false);
        opened.ChannelId = 0;
        Reject(opened, fixture.Bytes("badOpenPadding", "frame"));
        Require(opened.DecodeChunk(Frame(fixture.Bytes("openClient", "frame"))).Body!.Value.Span, fixture.Bytes("openClient", "body"));
        Console.WriteLine("PASS: independent protected MSG/CLO/OPN vectors, BCL RSA verification, chunk recovery and ownership.");
    }

    /// <summary>
    /// 每个方向的最终线上字节必须完全匹配独立生成的向量，不以自身往返替代黄金比较。
    /// </summary>
    private static void VerifySymmetric(SecureChunkFixture fixture, string vector, bool isClient, MessageSecurityMode mode)
    {
        var sender = fixture.Create(isClient, mode);
        var receiver = fixture.Create(!isClient, mode);
        var golden = fixture.Bytes(vector, "frame");
        var body = fixture.Bytes(vector, "body");
        var header = UaTcpHeader.Read(golden, int.MaxValue);
        Require(sender.EncodeChunk(header.Type, header.Chunk, fixture.Data.GetProperty("requestId").GetUInt32(), body), golden);
        var result = receiver.DecodeChunk(Frame(golden));
        Require(result.Body!.Value.Span, body);
        if (result.RequestId != fixture.Data.GetProperty("requestId").GetUInt32() || result.Abort != null)
        {
            throw new InvalidOperationException("Protected message identity verification failed.");
        }
    }

    /// <summary>
    /// 随机 OAEP 输出由 BCL 逐块解密和验签，再与固定完整明文比较；两种模式的 OPN 都加密。
    /// </summary>
    private static void VerifyOpen(SecureChunkFixture fixture, string vector, bool isClient, MessageSecurityMode mode)
    {
        var sender = fixture.Create(isClient, mode, false);
        var receiver = fixture.Create(!isClient, mode, false);
        if (isClient)
        {
            sender.ChannelId = receiver.ChannelId = 0;
        }
        var wire = sender.EncodeChunk(UaTcpMessageType.Open, (byte)'F', fixture.Data.GetProperty("requestId").GetUInt32(), fixture.Bytes(vector, "body"));
        var headerLength = fixture.Data.GetProperty(vector).GetProperty("headerLength").GetInt32();
        Require(wire.AsSpan(0, headerLength), fixture.Bytes(vector, "frame").AsSpan(0, headerLength));
        Require(fixture.DecodeOpenWithBcl(wire, isClient, vector), fixture.Bytes(vector, "plaintext"));
        Require(receiver.DecodeChunk(Frame(fixture.Bytes(vector, "frame"))).Body!.Value.Span, fixture.Bytes(vector, "body"));
    }

    /// <summary>
    /// 错误认证不能丢失前缀或提交序号；最终快照在连接退场后仍然稳定。
    /// </summary>
    private static void VerifyReassembly(SecureChunkFixture fixture, MessageSecurityMode mode)
    {
        var sender = fixture.Create(true, mode);
        var receiver = fixture.Create(false, mode);
        if (receiver.DecodeChunk(Frame(sender.EncodeChunk(UaTcpMessageType.Message, (byte)'C', 1, new byte[] { 1, 2 }))).Body != null)
        {
            throw new InvalidOperationException("A continued protected message was delivered too early.");
        }
        var final = sender.EncodeChunk(UaTcpMessageType.Message, (byte)'F', 1, new byte[] { 3 });
        var invalid = final.ToArray();
        invalid[^1] ^= 1;
        Reject(receiver, invalid);
        var completed = receiver.DecodeChunk(Frame(final)).Body!.Value;
        receiver.Clear();
        Require(completed.Span, new byte[] { 1, 2, 3 });
    }

    /// <summary>
    /// 负向向量必须以精确安全状态拒绝，退出后输入密文不得被解密或清零覆盖。
    /// </summary>
    private static void Reject(UaSecureConversation receiver, byte[] wire)
    {
        var original = wire.ToArray();
        try
        {
            receiver.DecodeChunk(Frame(wire));
        }
        catch (UaException exception) when (exception.StatusCode == UaStatusCodes.BadSecurityChecksFailed)
        {
            Require(wire, original);
            return;
        }
        throw new InvalidOperationException("An invalid protected message was accepted.");
    }

    /// <summary>
    /// 原生宿主以逐字节比较给出真实失败，不依赖日志匹配驱动结果。
    /// </summary>
    private static void Require(ReadOnlySpan<byte> actual, ReadOnlySpan<byte> expected)
    {
        if (!actual.SequenceEqual(expected))
        {
            throw new InvalidOperationException("Independent secure message bytes do not match.");
        }
    }

    /// <summary>
    /// 输入元数据来自固定线头，不从被测解码结果反推。
    /// </summary>
    private static UaTcpMessage Frame(byte[] wire)
    {
        return new UaTcpMessage(UaTcpHeader.Read(wire, int.MaxValue), wire);
    }
}
