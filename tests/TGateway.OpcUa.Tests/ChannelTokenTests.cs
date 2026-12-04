using System;
using System.Buffers.Binary;
using System.Security.Cryptography;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;
using TGateway.OpcUa.Verification;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 通过实际受保护帧检查 Token 代次、精确期限、接收交叠和失败原子性。
/// </summary>
public sealed class ChannelTokenTests
{
    /// <summary>
    /// 第一代线上 Token，测试不依赖固定向量中的旧标识。
    /// </summary>
    private const uint InitialToken = 1;

    /// <summary>
    /// 独立续期代次，不能只改头部编号而复用旧代密钥。
    /// </summary>
    private const uint RenewedToken = 2;

    /// <summary>
    /// 短期窗口完全由夹具时钟控制，不使用真实长等待。
    /// </summary>
    private const uint Lifetime = 10000;

    /// <summary>
    /// 服务器接受旧代在途请求直到新代认证，之后旧代请求立即失效且正常新代继续可用。
    /// </summary>
    [TestCase(MessageSecurityMode.Sign)]
    [TestCase(MessageSecurityMode.SignAndEncrypt)]
    public void OldRequestsAreAcceptedOnlyBeforeTheRenewedTokenIsAuthenticated(MessageSecurityMode mode)
    {
        using var fixture = new SecureChunkFixture();
        var clock = new HandshakeClock();
        var client = fixture.Create(true, mode, false);
        var server = fixture.Create(false, mode, false);
        var clientNonce = RandomNumberGenerator.GetBytes(32);
        var serverNonce = RandomNumberGenerator.GetBytes(32);
        Install(client, server, InitialToken, clientNonce, serverNonce, clock);
        var oldFirst = client.EncodeChunk(UaTcpMessageType.Message, (byte)'F', 1, new byte[] { 11 });
        var oldSecond = client.EncodeChunk(UaTcpMessageType.Message, (byte)'F', 2, new byte[] { 12 });
        clock.Advance(TimeSpan.FromMilliseconds(5000));
        clientNonce = RandomNumberGenerator.GetBytes(32);
        serverNonce = RandomNumberGenerator.GetBytes(32);
        server.InstallToken(RenewedToken, Lifetime, clientNonce, serverNonce, false, clock, clock.GetTimestamp());
        var oldResponse = server.EncodeChunk(UaTcpMessageType.Message, (byte)'F', 1, new byte[] { 21 });
        Assert.That(TokenId(oldResponse), Is.EqualTo(InitialToken));
        client.InstallToken(RenewedToken, Lifetime, clientNonce, serverNonce, true, clock, clock.GetTimestamp());
        Assert.That(client.DecodeChunk(Frame(oldResponse)).Body!.Value.ToArray(), Is.EqualTo(new byte[] { 21 }));
        Assert.That(server.DecodeChunk(Frame(oldFirst)).Body!.Value.ToArray(), Is.EqualTo(new byte[] { 11 }));
        Assert.That(server.DecodeChunk(Frame(oldSecond)).Body!.Value.ToArray(), Is.EqualTo(new byte[] { 12 }));
        var current = client.EncodeChunk(UaTcpMessageType.Message, (byte)'F', 3, new byte[] { 13 });
        Assert.That(TokenId(current), Is.EqualTo(RenewedToken));
        Assert.That(server.DecodeChunk(Frame(current)).Body!.Value.ToArray(), Is.EqualTo(new byte[] { 13 }));
        RequireStatus(() => server.DecodeChunk(Frame(oldSecond)), UaStatusCodes.BadSecureChannelTokenUnknown);
        var currentResponse = server.EncodeChunk(UaTcpMessageType.Message, (byte)'F', 2, new byte[] { 22 });
        Assert.That(TokenId(currentResponse), Is.EqualTo(RenewedToken));
        Assert.That(client.DecodeChunk(Frame(currentResponse)).Body!.Value.ToArray(), Is.EqualTo(new byte[] { 22 }));
        Assert.That(server.DecodeChunk(Frame(client.EncodeChunk(UaTcpMessageType.Message, (byte)'F', 4, new byte[] { 14 }))).Body!.Value.ToArray(),
            Is.EqualTo(new byte[] { 14 }));
    }

    /// <summary>
    /// 请求精确截止与客户端响应宽限各自覆盖前一刻、截止及后一刻，拒绝不会消费合法序号。
    /// </summary>
    [TestCase(false, 9999, true, TestName = "TokenExpiry_ServerBefore")]
    [TestCase(false, 10000, false, TestName = "TokenExpiry_ServerAt")]
    [TestCase(false, 10001, false, TestName = "TokenExpiry_ServerAfter")]
    [TestCase(true, 12499, true, TestName = "TokenExpiry_ClientBeforeGrace")]
    [TestCase(true, 12500, false, TestName = "TokenExpiry_ClientAtGrace")]
    [TestCase(true, 12501, false, TestName = "TokenExpiry_ClientAfterGrace")]
    public void RequestExpiryAndResponseGraceUseDistinctExactBoundaries(bool receivingClient, int elapsed, bool accepted)
    {
        using var fixture = new SecureChunkFixture();
        var clock = new HandshakeClock();
        var sender = fixture.Create(!receivingClient, MessageSecurityMode.SignAndEncrypt, false);
        var receiver = fixture.Create(receivingClient, MessageSecurityMode.SignAndEncrypt, false);
        var clientNonce = RandomNumberGenerator.GetBytes(32);
        var serverNonce = RandomNumberGenerator.GetBytes(32);
        sender.InstallToken(InitialToken, Lifetime, clientNonce, serverNonce, !receivingClient, clock, 0);
        receiver.InstallToken(InitialToken, Lifetime, clientNonce, serverNonce, receivingClient, clock, 0);
        var wire = sender.EncodeChunk(UaTcpMessageType.Message, (byte)'F', 1, new byte[] { 42 });
        clock.Advance(TimeSpan.FromMilliseconds(elapsed));
        if (accepted)
            Assert.That(receiver.DecodeChunk(Frame(wire)).Body!.Value.ToArray(), Is.EqualTo(new byte[] { 42 }));
        else
            RequireStatus(() => receiver.DecodeChunk(Frame(wire)), UaStatusCodes.BadSecureChannelTokenUnknown);
        RequireStatus(() => receiver.EncodeChunk(UaTcpMessageType.Message, (byte)'F', 2, new byte[] { 43 }),
            elapsed < Lifetime ? UaStatusCodes.Good : UaStatusCodes.BadSecureChannelTokenUnknown, elapsed < Lifetime);
    }

    /// <summary>
    /// 错误新代认证不能撤销旧代资格，后继合法的新代仍可触发切换。
    /// </summary>
    [TestCase(MessageSecurityMode.Sign)]
    [TestCase(MessageSecurityMode.SignAndEncrypt)]
    public void InvalidRenewedAuthenticationDoesNotRetireTheOldToken(MessageSecurityMode mode)
    {
        using var fixture = new SecureChunkFixture();
        var clock = new HandshakeClock();
        var oldClient = fixture.Create(true, mode, false);
        var newClient = fixture.Create(true, mode, false);
        var server = fixture.Create(false, mode, false);
        var nonce = RandomNumberGenerator.GetBytes(32);
        Install(oldClient, server, InitialToken, nonce, nonce, clock);
        var nextNonce = RandomNumberGenerator.GetBytes(32);
        server.InstallToken(RenewedToken, Lifetime, nextNonce, nonce, false, clock, 0);
        newClient.InstallToken(RenewedToken, Lifetime, nextNonce, nonce, true, clock, 0);
        var current = newClient.EncodeChunk(UaTcpMessageType.Message, (byte)'F', 1, new byte[] { 7 });
        var bad = current.AsSpan().ToArray();
        bad[^1] ^= 1;
        RequireStatus(() => server.DecodeChunk(Frame(bad)), UaStatusCodes.BadSecurityChecksFailed);
        Assert.That(server.DecodeChunk(Frame(oldClient.EncodeChunk(UaTcpMessageType.Message, (byte)'F', 1, new byte[] { 8 }))).Body!.Value.ToArray(),
            Is.EqualTo(new byte[] { 8 }));
        var next = newClient.EncodeChunk(UaTcpMessageType.Message, (byte)'F', 2, new byte[] { 9 });
        Assert.That(server.DecodeChunk(Frame(next)).Body!.Value.ToArray(), Is.EqualTo(new byte[] { 9 }));
        Assert.That(TokenId(server.EncodeChunk(UaTcpMessageType.Message, (byte)'F', 3, new byte[] { 10 })), Is.EqualTo(RenewedToken));
    }

    /// <summary>
    /// 重复编号、零期限和坏派生输入均不能替换当前代；关闭后迟到安装也不能复活密钥。
    /// </summary>
    [Test]
    public void FailedTokenInstallationPreservesTheActiveGenerationAndClosedChannelsStayClosed()
    {
        using var fixture = new SecureChunkFixture();
        var clock = new HandshakeClock();
        var client = fixture.Create(true, MessageSecurityMode.SignAndEncrypt, false);
        var server = fixture.Create(false, MessageSecurityMode.SignAndEncrypt, false);
        var nonce = RandomNumberGenerator.GetBytes(32);
        Install(client, server, InitialToken, nonce, nonce, clock);
        RequireStatus(() => client.InstallToken(InitialToken, Lifetime, nonce, nonce, true, clock, 0), UaStatusCodes.BadSecureChannelTokenUnknown);
        RequireStatus(() => client.InstallToken(RenewedToken, 0, nonce, nonce, true, clock, 0), UaStatusCodes.BadSecureChannelTokenUnknown);
        Assert.Throws<ArgumentException>(() => client.InstallToken(RenewedToken, Lifetime, nonce.AsSpan(1), nonce, true, clock, 0));
        Assert.That(server.DecodeChunk(Frame(client.EncodeChunk(UaTcpMessageType.Message, (byte)'F', 1, new byte[] { 42 }))).Body!.Value.ToArray(),
            Is.EqualTo(new byte[] { 42 }));
        client.Clear();
        Assert.Throws<ObjectDisposedException>(() => client.InstallToken(RenewedToken, Lifetime, nonce, nonce, true, clock, 0));
    }

    /// <summary>
    /// 双向安装使用同一独立 nonce 原文，连接角色决定各自收发密钥方向。
    /// </summary>
    private static void Install(UaSecureConversation client, UaSecureConversation server, uint id,
        byte[] clientNonce, byte[] serverNonce, HandshakeClock clock)
    {
        client.InstallToken(id, Lifetime, clientNonce, serverNonce, true, clock, clock.GetTimestamp());
        server.InstallToken(id, Lifetime, clientNonce, serverNonce, false, clock, clock.GetTimestamp());
    }

    /// <summary>
    /// 独立读取线上 Token 头，不以通道内部属性代替实际发送身份。
    /// </summary>
    private static uint TokenId(byte[] wire)
    {
        return BinaryPrimitives.ReadUInt32LittleEndian(wire.AsSpan(UaSecureConversation.BaseHeaderLength));
    }

    /// <summary>
    /// 包装真实完整线上头部，错误测试不修改生产传输对象的元数据。
    /// </summary>
    private static UaTcpMessage Frame(byte[] wire)
    {
        return new UaTcpMessage(UaTcpHeader.Read(wire, int.MaxValue), wire);
    }

    /// <summary>
    /// 正反分区分别核对实际动作或精确协议状态，不能用任意异常冒充安全拒绝。
    /// </summary>
    private static void RequireStatus(Action action, uint status, bool accepted = false)
    {
        if (accepted)
            Assert.DoesNotThrow(action);
        else
            Assert.That(Assert.Throws<UaException>(action)!.StatusCode, Is.EqualTo(status));
    }
}
