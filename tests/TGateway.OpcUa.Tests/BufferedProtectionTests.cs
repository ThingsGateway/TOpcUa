using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;
using TGateway.OpcUa.Verification;

namespace TGateway.OpcUa.Tests;

/// <summary>借用接收缓冲仍验证原始线上字节、严格认证和跨块所有权，异步服务只取得独占模型。</summary>
public sealed class BufferedProtectionTests
{
    /// <summary>独立黄金帧在两种模式和两个方向下解密，借用期间正文有效且原始密文不变。</summary>
    [TestCase("signClient", false, MessageSecurityMode.Sign)]
    [TestCase("encryptClient", false, MessageSecurityMode.SignAndEncrypt)]
    [TestCase("signServerClose", true, MessageSecurityMode.Sign)]
    [TestCase("encryptServer", true, MessageSecurityMode.SignAndEncrypt)]
    public void BorrowedReceiveMatchesIndependentGoldenBytes(string vector, bool isClient, MessageSecurityMode mode)
    {
        using var fixture = new SecureChunkFixture();
        var receiver = fixture.Create(isClient, mode);
        var wire = fixture.Bytes(vector, "frame");
        using var buffer = UaMessageEncoding.CreateBuffer();
        var result = receiver.DecodeChunkToBuffer(new UaTcpMessage(UaTcpHeader.Read(wire, int.MaxValue), wire), buffer);
        Assert.That(result.Body!.Value.Span.SequenceEqual(fixture.Bytes(vector, "body")), Is.True);
        Assert.That(wire, Is.EqualTo(fixture.Bytes(vector, "frame")));
        Assert.That(result.Body.Value.Span.Overlaps(buffer.TotalMemory.Span), Is.EqualTo(mode == MessageSecurityMode.SignAndEncrypt));
        Assert.That(result.Abort, Is.Null);
    }

    /// <summary>每块借用存储被覆写后，重组器仍交付完整独占正文；后继单块也能继续使用同一缓冲。</summary>
    [TestCase(UaSecurityPolicies.Basic256Sha256)]
    [TestCase(UaSecurityPolicies.Aes128_Sha256_RsaOaep)]
    [TestCase(UaSecurityPolicies.Aes256_Sha256_RsaPss)]
    public void ReassemblyOutlivesBorrowedReceiveBuffer(string policyUri)
    {
        using var fixture = new SecureChunkFixture();
        var policy = UaRsaSecurityPolicy.Resolve(policyUri);
        var sender = fixture.Create(true, MessageSecurityMode.SignAndEncrypt, policy: policy);
        var receiver = fixture.Create(false, MessageSecurityMode.SignAndEncrypt, policy: policy);
        const uint requestId = 29;
        const int prefixLength = 2048;
        var prefix = Enumerable.Repeat((byte)41, prefixLength).ToArray();
        var suffix = new byte[] { 17, 23, 31 };
        using var buffer = UaMessageEncoding.CreateBuffer();
        var first = sender.EncodeChunk(UaTcpMessageType.Message, (byte)'C', requestId, prefix);
        Assert.That(receiver.DecodeChunkToBuffer(Frame(first), buffer).Body, Is.Null);
        buffer.Clear();
        var final = sender.EncodeChunk(UaTcpMessageType.Message, (byte)'F', requestId, suffix);
        var result = receiver.DecodeChunkToBuffer(Frame(final), buffer);
        Assert.That(result.Body!.Value.Span.Overlaps(buffer.TotalMemory.Span), Is.False);
        buffer.Clear();
        Assert.That(result.Body.Value.Span[..prefixLength].SequenceEqual(prefix), Is.True);
        Assert.That(result.Body.Value.Span[prefixLength..].SequenceEqual(suffix), Is.True);
        var following = sender.EncodeChunk(UaTcpMessageType.Message, (byte)'F', requestId + 1, suffix);
        var next = receiver.DecodeChunkToBuffer(Frame(following), buffer);
        Assert.That(next.Body!.Value.Span.SequenceEqual(suffix), Is.True);
        Assert.That(next.RequestId, Is.EqualTo(requestId + 1));
    }

    /// <summary>无效签名清除已经产生的借用明文且不提交序号，同一位置的合法帧仍可解码。</summary>
    [Test]
    public void FailedAuthenticationClearsBufferAndPreservesReceiveSequence()
    {
        using var fixture = new SecureChunkFixture();
        var sender = fixture.Create(true, MessageSecurityMode.SignAndEncrypt);
        var receiver = fixture.Create(false, MessageSecurityMode.SignAndEncrypt);
        const uint requestId = 37;
        var payload = new byte[] { 11, 19, 29 };
        var valid = sender.EncodeChunk(UaTcpMessageType.Message, (byte)'F', requestId, payload);
        var invalid = valid.ToArray();
        invalid[^1] ^= byte.MaxValue;
        using var buffer = UaMessageEncoding.CreateBuffer();
        Assert.That(() => receiver.DecodeChunkToBuffer(Frame(invalid), buffer), Throws.TypeOf<UaException>()
            .With.Property(nameof(UaException.StatusCode)).EqualTo(UaStatusCodes.BadSecurityChecksFailed));
        Assert.That(buffer.TotalMemory.Span[..valid.Length].IndexOfAnyExcept((byte)0), Is.EqualTo(-1));
        var decoded = receiver.DecodeChunkToBuffer(Frame(valid), buffer);
        Assert.That(decoded.Body!.Value.Span.SequenceEqual(payload), Is.True);
        Assert.That(valid, Is.Not.EqualTo(invalid));
    }

    /// <summary>加密单块和多块响应中的扩展值在后继收包与双方关闭后仍可读取和独立修改。</summary>
    [TestCase(4096)]
    [TestCase(96000)]
    public async Task EncryptedResponsesKeepOwnedExtensionBodiesAfterBufferReuse(int length)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var security = new SecurityHandshakeFixture();
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, security.Clock)
        {
            Security = security.ServerOptions(MessageSecurityMode.SignAndEncrypt)
        };
        var valueId = new UaNodeId("Buffered.Extension", 1);
        var expected = new Argument { Name = new string('x', length) };
        var encoded = UaMessageEncoding.EncodeExtension(expected);
        server.AddressSpace.AddNode(new(valueId, NodeClass.Variable, new(1, "Extension"), default,
            UaNodeIds.BaseDataType, new(new UaVariant(UaBuiltInType.ExtensionObject, encoded)), true));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient
        {
            ApplicationUri = SecurityHandshakeFixture.ClientUri,
            TimeProvider = security.Clock,
            Security = security.ClientOptions(MessageSecurityMode.SignAndEncrypt)
        };
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        UaExtensionObject saved = default;
        for (var index = 0; index < 4; index++)
        {
            var response = await client.ReadAsync(new ReadRequest
            {
                TimestampsToReturn = TimestampsToReturn.Neither,
                NodesToRead = [new ReadValueId { NodeId = valueId, AttributeId = UaAttributeIds.Value }]
            }, timeout.Token);
            var actual = (UaExtensionObject)response.Results![0].Value!.Value.Value!;
            Assert.That(((Argument)UaMessageEncoding.DecodeExtension(actual)!).Name, Is.EqualTo(expected.Name));
            if (index == 0) saved = actual;
        }
        await client.DisposeAsync();
        await server.DisposeAsync();
        Assert.That(((Argument)UaMessageEncoding.DecodeExtension(saved)!).Name, Is.EqualTo(expected.Name));
        var changed = UaMessageEncoding.EncodeExtension(new Argument { Name = new string('y', length) });
        changed.Body!.CopyTo(saved.Body!, 0);
        Assert.That(((Argument)UaMessageEncoding.DecodeExtension(saved)!).Name, Is.EqualTo(new string('y', length)));
        Assert.That(((Argument)UaMessageEncoding.DecodeExtension(encoded)!).Name, Is.EqualTo(expected.Name));
    }

    /// <summary>包装独占线上帧，后续借用解密不得改写这份输入。</summary>
    private static UaTcpMessage Frame(byte[] bytes) => new(UaTcpHeader.Read(bytes, int.MaxValue), bytes);
}
