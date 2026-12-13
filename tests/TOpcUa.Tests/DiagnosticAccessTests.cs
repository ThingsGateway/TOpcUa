using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>真实双会话和双向证书链验证诊断的所有权、加密、动态角色撤销及启禁写入合同。</summary>
public sealed class DiagnosticAccessTests
{
    /// <summary>测试类独占证书材料，服务器与客户端仅在各自测试存活期间借用。</summary>
    private SecurityHandshakeFixture _fixture = null!;
    /// <summary>证书生成成本与协议用例分开，仍使用真实应用签名和离线信任链。</summary>
    [OneTimeSetUp]
    public void CreateCertificates() => _fixture = new SecurityHandshakeFixture();
    /// <summary>所有连接结束后释放本类拥有的CA和应用私钥。</summary>
    [OneTimeTearDown]
    public void ReleaseCertificates() => _fixture.Dispose();

    /// <summary>普通会话只看自身；管理员跨会话访问要求加密，安全结构连拥有者也不能通过明文或只签名通道读取。</summary>
    [TestCase(MessageSecurityMode.None, false, TestName = "Diagnostics_AccessNoneOwner")]
    [TestCase(MessageSecurityMode.None, true, TestName = "Diagnostics_AccessNoneAdmin")]
    [TestCase(MessageSecurityMode.Sign, false, TestName = "Diagnostics_AccessSignOwner")]
    [TestCase(MessageSecurityMode.Sign, true, TestName = "Diagnostics_AccessSignAdmin")]
    [TestCase(MessageSecurityMode.SignAndEncrypt, false, TestName = "Diagnostics_AccessEncryptedOwner")]
    [TestCase(MessageSecurityMode.SignAndEncrypt, true, TestName = "Diagnostics_AccessEncryptedAdmin")]
    public async Task SessionArraysAndFieldsRespectOwnershipEncryptionAndCurrentRoles(MessageSecurityMode mode, bool administrator)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var privileged = administrator; UaNodeId adminToken = default;
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, _fixture.Clock)
        {
            Security = mode == MessageSecurityMode.None ? null : _fixture.ServerOptions(mode),
            Authorization = new UaAuthorizationOptions
            {
                ResolveRoles = user => privileged && user.SessionToken == adminToken
                ? new[] { UaNodeIds.WellKnownRoleSecurityAdmin } : Array.Empty<UaNodeId>()
            }
        };
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var first = CreateClient(mode); await first.ConnectAsync(endpoint, timeout.Token); await first.OpenSessionAsync(timeout.Token);
        await using var second = CreateClient(mode); await second.ConnectAsync(endpoint, timeout.Token); await second.OpenSessionAsync(timeout.Token);
        adminToken = second.AuthenticationToken;
        var own = server.FindSession(second.AuthenticationToken).Diagnostics!.Capture().SessionId;
        var other = server.FindSession(first.AuthenticationToken).Diagnostics!.Capture().SessionId;
        var all = administrator && mode == MessageSecurityMode.SignAndEncrypt;
        var secondArray = DecodeSessions(await Read(second, UaNodeIds.SessionDiagnosticsArray, timeout.Token));
        Assert.That(secondArray.Select(value => value.SessionId), Is.EquivalentTo(all ? new[] { own, other } : new[] { own }));
        var firstArray = DecodeSessions(await Read(first, UaNodeIds.SessionDiagnosticsArray, timeout.Token));
        Assert.That(firstArray.Select(value => value.SessionId), Is.EqualTo(new[] { other }));
        var ownRoot = await Read(second, own, timeout.Token, UaAttributeIds.NodeClass);
        Assert.That(ownRoot.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var otherRoot = await Read(second, other, timeout.Token, UaAttributeIds.NodeClass);
        Assert.That(otherRoot.StatusCode, Is.EqualTo(all ? UaStatusCodes.Good : UaStatusCodes.BadUserAccessDenied));
        var security = await Read(second, UaNodeIds.SessionSecurityDiagnosticsArray, timeout.Token);
        if (mode != MessageSecurityMode.SignAndEncrypt)
        {
            Assert.That(security.StatusCode, Is.EqualTo(UaStatusCodes.BadSecurityModeInsufficient)); Assert.That(security.Value, Is.Null);
        }
        else
        {
            Assert.That(security.StatusCode, Is.EqualTo(UaStatusCodes.Good));
            var values = ((UaExtensionObject[])security.Value!.Value.Value!).Select(value => (SessionSecurityDiagnosticsDataType)UaMessageEncoding.DecodeExtension(value)!).ToArray();
            Assert.That(values.Select(value => value.SessionId), Is.EquivalentTo(all ? new[] { own, other } : new[] { own }));
            foreach (var value in values)
            {
                Assert.That(value.SecurityMode, Is.EqualTo(mode)); Assert.That(value.SecurityPolicyUri, Is.EqualTo(UaSecurityPolicies.Basic256Sha256));
                Assert.That(value.ClientCertificate, Is.EqualTo(_fixture.ClientOptions(mode).ApplicationCertificateChain.ToArray()));
                Assert.That(value.AuthenticationMechanism, Is.EqualTo(UserTokenType.Anonymous.ToString()));
                Assert.That(value.ClientUserIdHistory, Is.EqualTo(new[] { SecurityHandshakeFixture.ClientUri }));
            }
        }
        var browsed = await second.BrowseAsync(new BrowseRequest
        {
            NodesToBrowse = new[] { new BrowseDescription {
            NodeId = UaNodeIds.SessionsDiagnosticsSummary, BrowseDirection = BrowseDirection.Forward,
            ReferenceTypeId = UaNodeIds.HasComponent, IncludeSubtypes = true, ResultMask = UaBrowseResultMasks.All } }
        }, timeout.Token);
        var roots = browsed.Results!.Single().References!.Where(reference => reference.NodeClass == NodeClass.Object).Select(reference => reference.NodeId.NodeId);
        Assert.That(roots, Is.EquivalentTo(all ? new[] { own, other } : new[] { own }));
        var firstSubscription = (await first.CreateSubscriptionAsync(new CreateSubscriptionRequest
        {
            RequestedPublishingInterval = 100,
            RequestedMaxKeepAliveCount = 10,
            RequestedLifetimeCount = 1000
        }, timeout.Token)).SubscriptionId;
        var secondSubscription = (await second.CreateSubscriptionAsync(new CreateSubscriptionRequest
        {
            RequestedPublishingInterval = 100,
            RequestedMaxKeepAliveCount = 10,
            RequestedLifetimeCount = 1000
        }, timeout.Token)).SubscriptionId;
        var subscriptions = DecodeSubscriptions(await Read(second, UaNodeIds.SubscriptionDiagnosticsArray, timeout.Token));
        Assert.That(subscriptions.Select(value => value.SubscriptionId), Is.EquivalentTo(all ? new[] { firstSubscription, secondSubscription } : new[] { secondSubscription }));
        Assert.That(subscriptions.Select(value => value.SessionId), Is.EquivalentTo(all ? new[] { own, other } : new[] { own }));
        Assert.That(DecodeSubscriptions(await Read(first, UaNodeIds.SubscriptionDiagnosticsArray, timeout.Token)).Select(value => value.SubscriptionId), Is.EqualTo(new[] { firstSubscription }));
        var subscriptionNodes = server.AddressSpace.Browse(new BrowseDescription
        {
            NodeId = UaNodeIds.SubscriptionDiagnosticsArray,
            BrowseDirection = BrowseDirection.Forward,
            ReferenceTypeId = UaNodeIds.HasComponent,
            ResultMask = UaBrowseResultMasks.All
        });
        var otherSubscriptionNode = subscriptionNodes.Select(value => value.NodeId.NodeId).Single(id =>
        {
            Assert.That(server.AddressSpace.TryGetNode(id, out var node), Is.True);
            return ((SubscriptionDiagnosticsDataType)UaMessageEncoding.DecodeExtension((UaExtensionObject)node!.Read(UaAttributeIds.Value).Value!.Value.Value!)!).SubscriptionId == firstSubscription;
        });
        Assert.That((await Read(second, otherSubscriptionNode, timeout.Token)).StatusCode, Is.EqualTo(all ? UaStatusCodes.Good : UaStatusCodes.BadUserAccessDenied));
        privileged = false;
        Assert.That(DecodeSessions(await Read(second, UaNodeIds.SessionDiagnosticsArray, timeout.Token)).Select(value => value.SessionId), Is.EqualTo(new[] { own }));
        Assert.That(DecodeSubscriptions(await Read(second, UaNodeIds.SubscriptionDiagnosticsArray, timeout.Token)).Select(value => value.SubscriptionId), Is.EqualTo(new[] { secondSubscription }));
        Assert.That((await Read(second, otherSubscriptionNode, timeout.Token)).StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That((await Read(second, other, timeout.Token, UaAttributeIds.NodeClass)).StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That((await Read(first, UaNodeIds.NamespaceArray, timeout.Token)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>只有宿主授予的管理员能写启禁；类型错误、范围错误和撤权都不能改变真实采集状态。</summary>
    [Test]
    public async Task FlagWritesValidateRoleTypeAndRangeBeforeChangingCollection()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20)); var privileged = true;
        await using var server = new UaServer
        {
            Authorization = new UaAuthorizationOptions
            {
                ResolveRoles = _ => privileged
            ? new[] { UaNodeIds.WellKnownRoleSecurityAdmin } : Array.Empty<UaNodeId>()
            }
        };
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient(); await client.ConnectAsync(endpoint, timeout.Token); await client.OpenSessionAsync(timeout.Token);
        var original = server.FindSession(client.AuthenticationToken).SessionId;
        Assert.That(await Write(client, UaVariant.FromUInt32(0), null, timeout.Token), Is.EqualTo(UaStatusCodes.BadTypeMismatch)); Assert.That(server.Diagnostics.Enabled, Is.True);
        Assert.That(await Write(client, UaVariant.FromBoolean(false), "0", timeout.Token), Is.EqualTo(UaStatusCodes.BadIndexRangeInvalid)); Assert.That(server.Diagnostics.Enabled, Is.True);
        Assert.That(await Write(client, UaVariant.FromBoolean(false), null, timeout.Token), Is.EqualTo(UaStatusCodes.Good)); Assert.That(server.Diagnostics.Enabled, Is.False);
        Assert.That(server.AddressSpace.TryGetNode(original, out _), Is.False);
        Assert.That(await Write(client, UaVariant.FromBoolean(true), null, timeout.Token), Is.EqualTo(UaStatusCodes.Good)); Assert.That(server.Diagnostics.Enabled, Is.True);
        Assert.That(server.AddressSpace.TryGetNode(original, out _), Is.True);
        privileged = false;
        Assert.That(await Write(client, UaVariant.FromBoolean(false), null, timeout.Token), Is.EqualTo(UaStatusCodes.BadUserAccessDenied)); Assert.That(server.Diagnostics.Enabled, Is.True);
        Assert.That((await Read(client, UaNodeIds.NamespaceArray, timeout.Token)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>客户端应用URI与其证书SAN一致，每条连接拥有独立安全通道和逻辑会话。</summary>
    private UaClient CreateClient(MessageSecurityMode mode) => new()
    {
        ApplicationUri = SecurityHandshakeFixture.ClientUri,
        TimeProvider = _fixture.Clock,
        Security = mode == MessageSecurityMode.None ? null : _fixture.ClientOptions(mode)
    };
    /// <summary>
    /// 每个返回元素必须是独立标准订阅结构，读取品质失败不能被空数组掩盖。
    /// </summary>
    private static SubscriptionDiagnosticsDataType[] DecodeSubscriptions(UaDataValue value)
    {
        Assert.That(value.StatusCode, Is.EqualTo(UaStatusCodes.Good)); Assert.That(value.Value!.Value.Type, Is.EqualTo(UaBuiltInType.ExtensionObject));
        return ((UaExtensionObject[])value.Value.Value.Value!).Select(encoded => (SubscriptionDiagnosticsDataType)UaMessageEncoding.DecodeExtension(encoded)!).ToArray();
    }
    /// <summary>数组中的每个ExtensionObject必须是标准会话诊断，拒绝空正文或用错误结构伪造成功。</summary>
    private static SessionDiagnosticsDataType[] DecodeSessions(UaDataValue value)
    {
        Assert.That(value.StatusCode, Is.EqualTo(UaStatusCodes.Good)); Assert.That(value.Value!.Value.Type, Is.EqualTo(UaBuiltInType.ExtensionObject));
        return ((UaExtensionObject[])value.Value.Value.Value!).Select(encoded => (SessionDiagnosticsDataType)UaMessageEncoding.DecodeExtension(encoded)!).ToArray();
    }
    /// <summary>标准读取断言完整服务头与响应数量，权限状态由具体用例断言。</summary>
    private static async Task<UaDataValue> Read(UaClient client, UaNodeId id, CancellationToken cancellation, uint attribute = UaAttributeIds.Value)
    {
        var result = await client.ReadAsync(new ReadRequest { NodesToRead = new[] { new ReadValueId { NodeId = id, AttributeId = attribute } } }, cancellation);
        Assert.That(result.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good)); Assert.That(result.Results, Has.Length.EqualTo(1)); return result.Results![0];
    }
    /// <summary>标志写入经过真实TCP和标准Write服务，每次只提交一个有明确类型和范围的操作。</summary>
    private static async Task<uint> Write(UaClient client, UaVariant value, string? range, CancellationToken cancellation)
    {
        var response = await client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[] { new WriteValue {
            NodeId = UaNodeIds.ServerDiagnosticsEnabledFlag, AttributeId = UaAttributeIds.Value, IndexRange = range, Value = new UaDataValue(value) } }
        }, cancellation);
        Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good)); return response.Results!.Single();
    }
}
