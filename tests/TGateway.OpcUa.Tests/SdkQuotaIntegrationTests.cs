using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;
using TGateway.OpcUa.Verification;

namespace TGateway.OpcUa.Tests;

/// <summary>非默认分块与字段配额贯通多监听、多安全策略、异步写入和会话恢复。</summary>
public sealed class SdkQuotaIntegrationTests
{
    /// <summary>初值和更新值都跨越客户端物理分块，验证实际重组而非仅检查配置。</summary>
    private const int PayloadLength = 20000;

    /// <summary>业务变量使用独立字符串身份，跨监听访问同一节点实例。</summary>
    private static readonly UaNodeId ValueId = new("quota-integration-value", 1);

    /// <summary>同一测试类仅共享证书原文，每个用例独占服务器与客户端生命周期。</summary>
    private SecurityHandshakeFixture _fixture = null!;

    /// <summary>创建有效双应用身份和离线撤销校验素材。</summary>
    [OneTimeSetUp]
    public void CreateCertificates() => _fixture = new();

    /// <summary>全部连接结束后归还证书句柄。</summary>
    [OneTimeTearDown]
    public void ReleaseCertificates() => _fixture.Dispose();

    /// <summary>业务确认前仍读旧值，确认后其他监听可读完整新值，续期和恢复保持配额。</summary>
    [TestCase(UaSecurityPolicies.Basic256Sha256)]
    [TestCase(UaSecurityPolicies.Aes128_Sha256_RsaOaep)]
    [TestCase(UaSecurityPolicies.Aes256_Sha256_RsaPss)]
    public async Task ChunkedAsyncWritePreservesSharedStateAndRecovery(string policy)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var entered = new TaskCompletionSource<UaValueWriteContext>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
        var limits = new UaEncodingLimits(512 * 1024, 24000, 65535);
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, _fixture.Clock)
        {
            Limits = limits,
            MaximumChunkLength = 32768,
            MaximumMessageChunks = 128,
            Security = new UaServerSecurityOptions
            {
                ApplicationCertificate = _fixture.ServerCertificate,
                ApplicationCertificateChain = CertificateFixture.EncodeChain(_fixture.ServerCertificate, _fixture.Certificates.Issuer),
                CertificateValidator = _fixture.Validator,
                AdditionalSecurityPolicyUris = new[] { UaSecurityPolicies.Aes128_Sha256_RsaOaep, UaSecurityPolicies.Aes256_Sha256_RsaPss }
            }
        };
        var original = new byte[PayloadLength];
        original[0] = 1;
        var updated = new byte[PayloadLength + 1];
        updated[0] = 2;
        updated[^1] = 3;
        server.AddressSpace.AddNode(new UaNode(ValueId, NodeClass.Variable, new(1, "Payload"), default,
            UaNodeIds.ByteString, new(new(UaBuiltInType.ByteString, original)), writable: true,
            options: new UaNodeOptions
            {
                ValueWriterAsync = async (context, cancellationToken) =>
                {
                    entered.TrySetResult(context);
                    return await release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
            }));
        var first = SecurityHandshakeFixture.AllocateEndpoint();
        string second;
        using (var reservation = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, new Uri(first).Port))
        {
            reservation.Start();
            second = SecurityHandshakeFixture.AllocateEndpoint();
        }
        await server.StartAsync(new[] { first, second }, timeout.Token);
        await using var writer = new UaClient
        {
            ApplicationUri = SecurityHandshakeFixture.ClientUri,
            TimeProvider = _fixture.Clock,
            Security = _fixture.ClientOptions(MessageSecurityMode.SignAndEncrypt, policy),
            Limits = limits,
            MaximumChunkLength = 16384,
            MaximumMessageChunks = 128
        };
        await using var reader = new UaClient
        {
            ApplicationUri = SecurityHandshakeFixture.ClientUri,
            TimeProvider = _fixture.Clock,
            Security = _fixture.ClientOptions(MessageSecurityMode.SignAndEncrypt, policy),
            Limits = limits,
            MaximumChunkLength = 16384,
            MaximumMessageChunks = 128
        };
        await writer.ConnectAsync(first, timeout.Token);
        await writer.OpenSessionAsync(timeout.Token);
        await reader.ConnectAsync(second, timeout.Token);
        await reader.OpenSessionAsync(timeout.Token);
        var endpoints = (await writer.GetEndpointsAsync(new(), timeout.Token)).Endpoints!;
        Assert.That(endpoints, Has.Length.EqualTo(6));
        Assert.That(endpoints.Count(endpoint => endpoint.SecurityPolicyUri == policy), Is.EqualTo(2));
        var pending = writer.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[] { new WriteValue { NodeId = ValueId, AttributeId = UaAttributeIds.Value,
                Value = new(new UaVariant(UaBuiltInType.ByteString, updated)) } }
        }, timeout.Token).AsTask();
        try
        {
            var context = await entered.Task.WaitAsync(timeout.Token);
            Assert.That(context.User!.Value.SessionToken, Is.EqualTo(writer.AuthenticationToken));
            Assert.That((byte[])context.Value.Value!.Value.Value!, Is.EqualTo(updated));
            Assert.That(pending.IsCompleted, Is.False);
            Assert.That(await ReadPayload(reader, timeout.Token), Is.EqualTo(original));
            release.SetResult(UaStatusCodes.Good);
            Assert.That((await pending).Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
            Assert.That(await ReadPayload(reader, timeout.Token), Is.EqualTo(updated));
            await writer.RenewSecureChannelAsync(timeout.Token);
            var authenticationToken = writer.AuthenticationToken;
            await using var restored = await writer.ReconnectAsync(timeout.Token);
            Assert.That(restored.AuthenticationToken, Is.EqualTo(authenticationToken));
            Assert.That(restored.Limits, Is.SameAs(limits));
            Assert.That(restored.MaximumChunkLength, Is.EqualTo(writer.MaximumChunkLength));
            Assert.That(restored.MaximumMessageChunks, Is.EqualTo(writer.MaximumMessageChunks));
            Assert.That(await ReadPayload(restored, timeout.Token), Is.EqualTo(updated));
        }
        finally
        {
            release.TrySetResult(UaStatusCodes.BadRequestCancelledByClient);
            await pending.WaitAsync(timeout.Token);
        }
    }

    /// <summary>每次通过网络读取完整字节串，响应内容和状态都必须正确。</summary>
    private static async Task<byte[]> ReadPayload(UaClient client, CancellationToken cancellationToken)
    {
        var result = (await client.ReadAsync(new ReadRequest
        {
            NodesToRead = new[] { new ReadValueId { NodeId = ValueId, AttributeId = UaAttributeIds.Value } }
        }, cancellationToken)).Results![0];
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(result.Value!.Value.Type, Is.EqualTo(UaBuiltInType.ByteString));
        return (byte[])result.Value.Value.Value!;
    }
}
