using System;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Validation;

/// <summary>
/// 在 JIT 和 NativeAOT 同一公开生产链路执行安全端点、会话签名、分块及按需续期。
/// </summary>
internal static class SecurityHandshakeValidation
{
    /// <summary>
    /// 业务节点使用独立命名空间字符串身份，不混用标准 NodeId 数值。
    /// </summary>
    private static readonly UaNodeId ValueId = new("SecureValidationValue", 1);

    /// <summary>
    /// 五种RSA策略的双模式分别创建独占监听器和客户端，所有失败均传播到程序退出码。
    /// </summary>
    internal static async Task VerifyAsync()
    {
        using var fixture = new SecurityHandshakeFixture();
        foreach (var (policyUri, mode) in new[]
        {
            (UaSecurityPolicies.Basic256Sha256, MessageSecurityMode.Sign),
            (UaSecurityPolicies.Basic256Sha256, MessageSecurityMode.SignAndEncrypt),
            (UaSecurityPolicies.Aes128_Sha256_RsaOaep, MessageSecurityMode.Sign),
            (UaSecurityPolicies.Aes128_Sha256_RsaOaep, MessageSecurityMode.SignAndEncrypt),
            (UaSecurityPolicies.Aes256_Sha256_RsaPss, MessageSecurityMode.Sign),
            (UaSecurityPolicies.Aes256_Sha256_RsaPss, MessageSecurityMode.SignAndEncrypt),
            (UaSecurityPolicies.Basic128Rsa15, MessageSecurityMode.Sign),
            (UaSecurityPolicies.Basic128Rsa15, MessageSecurityMode.SignAndEncrypt),
            (UaSecurityPolicies.Basic256, MessageSecurityMode.Sign),
            (UaSecurityPolicies.Basic256, MessageSecurityMode.SignAndEncrypt)
        })
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var clock = new HandshakeClock();
            var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
            var payload = Enumerable.Range(0, 150000).Select(index => (byte)index).ToArray();
            await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, clock) { Security = fixture.ServerOptions(mode, policyUri: policyUri) };
            server.AddressSpace.AddNode(new UaNode(ValueId, NodeClass.Variable, new UaQualifiedName(1, "SecureValidationValue"),
                new UaLocalizedText("SecureValidationValue"), UaNodeIds.ByteString, new UaDataValue(new UaVariant(UaBuiltInType.ByteString, payload)), true));
            await server.StartAsync(endpoint, timeout.Token);
            await using var client = new UaClient
            {
                ApplicationUri = SecurityHandshakeFixture.ClientUri,
                TimeProvider = clock,
                Security = fixture.ClientOptions(mode, policyUri)
            };
            await client.ConnectAsync(endpoint, timeout.Token);
            await client.OpenSessionAsync(timeout.Token);
            var endpoints = await client.GetEndpointsAsync(new GetEndpointsRequest(), timeout.Token);
            if (endpoints.Endpoints is not { Length: 1 } || endpoints.Endpoints[0].SecurityMode != mode
                || endpoints.Endpoints[0].SecurityPolicyUri != policyUri)
                throw new InvalidOperationException("The secure endpoint changed its selected policy or message mode.");
            var response = await client.ReadAsync(ReadValue(), timeout.Token);
            RequireBytes(response, payload);
            Array.Reverse(payload);
            var written = await client.WriteAsync(new WriteRequest
            {
                NodesToWrite = new[] { new WriteValue { NodeId = ValueId, AttributeId = UaAttributeIds.Value,
                    Value = new UaDataValue(new UaVariant(UaBuiltInType.ByteString, payload)) } }
            }, timeout.Token);
            if (written.Results is not { Length: 1 } || written.Results[0] != UaStatusCodes.Good)
                throw new InvalidOperationException("The secure write did not preserve its operation result.");
            await client.OpenSecureChannelAsync(new OpenSecureChannelRequest
            {
                RequestType = SecurityTokenRequestType.Renew,
                SecurityMode = mode,
                RequestedLifetime = 10000,
                ClientNonce = RandomNumberGenerator.GetBytes(UaRsaSecurityPolicy.Resolve(policyUri).NonceLength)
            }, timeout.Token);
            clock.Advance(TimeSpan.FromMilliseconds(7500));
            RequireBytes(await client.ReadAsync(ReadValue(), timeout.Token), payload);
            clock.Advance(TimeSpan.FromMilliseconds(2501));
            RequireBytes(await client.ReadAsync(ReadValue(), timeout.Token), payload);
            if (client.AuthenticationToken.IsNull || timeout.IsCancellationRequested)
                throw new InvalidOperationException("The secure session did not survive token renewal.");
            var original = client.AuthenticationToken;
            var duplicateRejected = false;
            try
            {
                await client.OpenSessionAsync(timeout.Token);
            }
            catch (InvalidOperationException)
            {
                duplicateRejected = true;
            }
            if (!duplicateRejected || client.AuthenticationToken != original)
                throw new InvalidOperationException("A duplicate session open changed the active authentication generation.");
            await client.CloseSessionAsync(new CloseSessionRequest { DeleteSubscriptions = true }, timeout.Token);
            if (!client.AuthenticationToken.IsNull)
                throw new InvalidOperationException("The secure client retained authentication after session close.");
            await client.OpenSessionAsync(timeout.Token);
            RequireBytes(await client.ReadAsync(ReadValue(), timeout.Token), payload);
            await client.OpenSecureChannelAsync(new OpenSecureChannelRequest
            {
                RequestType = SecurityTokenRequestType.Renew,
                SecurityMode = mode,
                RequestedLifetime = 3600000,
                ClientNonce = RandomNumberGenerator.GetBytes(UaRsaSecurityPolicy.Resolve(policyUri).NonceLength)
            }, timeout.Token);
            clock.Advance(TimeSpan.FromMilliseconds(60000));
            var expiredRejected = false;
            try
            {
                await client.ReadAsync(ReadValue(), timeout.Token);
            }
            catch (UaException exception) when (exception.StatusCode == UaStatusCodes.BadSessionClosed)
            {
                expiredRejected = true;
            }
            if (!expiredRejected || !client.AuthenticationToken.IsNull)
                throw new InvalidOperationException("The secure client retained an expired session authentication generation.");
            await client.OpenSessionAsync(timeout.Token);
            RequireBytes(await client.ReadAsync(ReadValue(), timeout.Token), payload);
            await client.CloseSessionAsync(new CloseSessionRequest { DeleteSubscriptions = true }, timeout.Token);
            Console.WriteLine($"PASS: {policyUri} {mode}, authenticated chains, session signatures, chunked read/write, renewal, close/reopen and expiration recovery.");
        }
    }

    /// <summary>
    /// 静态请求模型直接进入源生成编码和分派，不使用运行时反射创建服务。
    /// </summary>
    private static ReadRequest ReadValue()
    {
        return new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { new ReadValueId { NodeId = ValueId, AttributeId = UaAttributeIds.Value } }
        };
    }

    /// <summary>
    /// 核对精确业务字节与逐项状态，连接未抛错不能单独作为原生验收证据。
    /// </summary>
    private static void RequireBytes(ReadResponse response, byte[] expected)
    {
        if (response.Results is not { Length: 1 } || response.Results[0].StatusCode != UaStatusCodes.Good
            || response.Results[0].Value?.Value is not byte[] value || !value.AsSpan().SequenceEqual(expected))
            throw new InvalidOperationException("The secure response did not preserve the complete byte string.");
    }
}
