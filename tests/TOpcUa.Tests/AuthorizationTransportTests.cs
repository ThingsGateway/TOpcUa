using System;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 真实Foundation TCP验证认证主体、逐服务授权、续点及身份换代，不以同库内存调用替代线上合同。
/// </summary>
public sealed class AuthorizationTransportTests
{
    /// <summary>
    /// 宿主角色、业务对象、变量及方法均使用可识别字符串身份。
    /// </summary>
    private static readonly UaNodeId Role = new("transport-role", 1), Root = new("AuthorizedRoot", 1),
        Value = new("AuthorizedValue", 1), Other = new("OtherValue", 1), Method = new("AuthorizedMethod", 1);

    /// <summary>
    /// 匿名、用户名及证书主体都从真实激活产生，应用URI、会话Token与证书摘要不能由任意服务字段伪造。
    /// </summary>
    [TestCase(UserTokenType.Anonymous, MessageSecurityMode.None)]
    [TestCase(UserTokenType.Anonymous, MessageSecurityMode.Sign)]
    [TestCase(UserTokenType.UserName, MessageSecurityMode.Sign)]
    [TestCase(UserTokenType.UserName, MessageSecurityMode.SignAndEncrypt)]
    [TestCase(UserTokenType.Certificate, MessageSecurityMode.Sign)]
    [TestCase(UserTokenType.Certificate, MessageSecurityMode.SignAndEncrypt)]
    public async Task ProvenAuthenticationControlsReadAndWriteAndExposesTheExactPrincipal(UserTokenType tokenType, MessageSecurityMode mode)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var fixture = new SecurityHandshakeFixture();
        using var user = fixture.Certificates.CreateApplication(uri: null, host: null, usage: X509KeyUsageFlags.DigitalSignature, server: false);
        UaAuthenticatedUser? observed = null;
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, fixture.Clock)
        {
            Security = mode == MessageSecurityMode.None ? null : fixture.ServerOptions(mode),
            UserNameValidator = (name, secret) => name == "operator" && secret.SequenceEqual("password"u8),
            UserCertificateAuthentication = new UaUserCertificateAuthentication
            {
                CertificateValidator = new UaCertificateValidator(new UaCertificateValidationOptions
                {
                    TrustedCertificates = new[] { fixture.Certificates.Root },
                    IssuerCertificates = new[] { fixture.Certificates.Issuer },
                    RevocationLists = new ReadOnlyMemory<byte>[] { CertificateFixture.CreateCrl(fixture.Certificates.Root),
                        CertificateFixture.CreateCrl(fixture.Certificates.Issuer) },
                    TimeProvider = fixture.Clock
                }),
                Validator = certificate => certificate.RawDataMemory.Span.SequenceEqual(user.RawDataMemory.Span)
            },
            Authorization = new UaAuthorizationOptions
            {
                ResolveRoles = principal =>
            {
                observed = principal;
                return principal.TokenType == UserTokenType.Anonymous ? Array.Empty<UaNodeId>() : new[] { Role };
            }
            }
        };
        server.AddressSpace.AddNode(Variable(Value, PermissionType.Read | PermissionType.Browse));
        server.AddressSpace.AddNode(new UaNode(Other, NodeClass.Variable, new UaQualifiedName(1, "OtherValue"), default,
            UaNodeIds.Int32, new UaDataValue(UaVariant.FromInt32(7)), writable: true));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient
        {
            ApplicationUri = SecurityHandshakeFixture.ClientUri,
            TimeProvider = fixture.Clock,
            Security = mode == MessageSecurityMode.None ? null : fixture.ClientOptions(mode),
            UserIdentity = tokenType == UserTokenType.UserName ? new UaUserNameIdentity { UserName = "operator", PasswordUtf8 = "password"u8.ToArray() } : null,
            CertificateIdentity = tokenType == UserTokenType.Certificate ? new UaUserCertificateIdentity { Certificate = user } : null
        };
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var read = await client.ReadAsync(new ReadRequest
        {
            NodesToRead = new[]
            { new ReadValueId { NodeId = Value, AttributeId = UaAttributeIds.Value }, new ReadValueId { NodeId = Other, AttributeId = UaAttributeIds.Value } }
        }, timeout.Token);
        Assert.That(read.Results![0].StatusCode, Is.EqualTo(tokenType == UserTokenType.Anonymous ? UaStatusCodes.BadUserAccessDenied : UaStatusCodes.Good));
        if (tokenType != UserTokenType.Anonymous) Assert.That(read.Results[0].Value!.Value.GetInt32(), Is.EqualTo(42));
        else Assert.That(read.Results[0].Value, Is.Null);
        Assert.That(read.Results[1].Value!.Value.GetInt32(), Is.EqualTo(7));
        Assert.That(observed, Is.Not.Null);
        Assert.That(observed!.Value.TokenType, Is.EqualTo(tokenType));
        Assert.That(observed.Value.ApplicationUri, Is.EqualTo(SecurityHandshakeFixture.ClientUri));
        Assert.That(observed.Value.SessionToken, Is.EqualTo(client.AuthenticationToken));
        Assert.That(observed.Value.Subject, Is.EqualTo(tokenType switch
        {
            UserTokenType.Anonymous => SecurityHandshakeFixture.ClientUri,
            UserTokenType.UserName => "operator",
            _ => Convert.ToHexString(SHA256.HashData(user.RawData))
        }));
        var written = await client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[]
        {
            new WriteValue { NodeId = Value, AttributeId = UaAttributeIds.Value, Value = new UaDataValue(UaVariant.FromInt32(99)) },
            new WriteValue { NodeId = Other, AttributeId = UaAttributeIds.Value, Value = new UaDataValue(UaVariant.FromInt32(88)) }
        }
        }, timeout.Token);
        Assert.That(written.Results, Is.EqualTo(new[] { UaStatusCodes.BadUserAccessDenied, UaStatusCodes.Good }));
        server.AddressSpace.TryGetNode(Value, out var original);
        server.AddressSpace.TryGetNode(Other, out var changed);
        Assert.That(original!.Read(UaAttributeIds.Value).Value!.Value.GetInt32(), Is.EqualTo(42));
        Assert.That(changed!.Read(UaAttributeIds.Value).Value!.Value.GetInt32(), Is.EqualTo(88));
    }

    /// <summary>
    /// 浏览续点在根节点或目标节点撤权后重新过滤，路径转换不能穿过隐藏节点抵达公开后代。
    /// </summary>
    [TestCase(false, TestName = "AuthorizationBrowse_TargetRevoked")]
    [TestCase(true, TestName = "AuthorizationBrowse_RootRevoked")]
    public async Task BrowseContinuationAndPathTranslationRecheckEveryVisibleNode(bool restrictRoot)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var allowed = true;
        await using var server = new UaServer
        {
            Authorization = new UaAuthorizationOptions
            { ResolveRoles = _ => Volatile.Read(ref allowed) ? new[] { Role } : Array.Empty<UaNodeId>() }
        };
        server.AddressSpace.AddNode(new UaNode(Root, NodeClass.Object, new UaQualifiedName(1, "AuthorizedRoot"), default,
            options: restrictRoot ? Options(PermissionType.Browse) : null));
        server.AddressSpace.AddNode(Variable(Value, PermissionType.Read | PermissionType.Browse));
        server.AddressSpace.AddNode(Variable(Other, PermissionType.Read | PermissionType.Browse));
        server.AddressSpace.AddReference(Root, UaNodeIds.HasComponent, Value);
        server.AddressSpace.AddReference(Root, UaNodeIds.HasComponent, Other);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var first = (await client.BrowseAsync(new BrowseRequest
        {
            RequestedMaxReferencesPerNode = 1,
            NodesToBrowse = new[] { Browse(Root) }
        }, timeout.Token)).Results![0];
        Assert.That(first.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(first.References!.Single().NodeId.NodeId, Is.EqualTo(Value));
        Assert.That(first.ContinuationPoint, Has.Length.EqualTo(16));
        Volatile.Write(ref allowed, false);
        var denied = (await client.BrowseNextAsync(new BrowseNextRequest { ContinuationPoints = new[] { first.ContinuationPoint! } }, timeout.Token)).Results![0];
        Assert.That(denied.StatusCode, Is.EqualTo(restrictRoot ? UaStatusCodes.BadUserAccessDenied : UaStatusCodes.Good));
        Assert.That(denied.References, Is.Null.Or.Empty);
        var translated = (await client.TranslateBrowsePathsToNodeIdsAsync(new TranslateBrowsePathsToNodeIdsRequest
        {
            BrowsePaths = new[] { new BrowsePath { StartingNode = Root, RelativePath = new RelativePath { Elements = new[]
            { new RelativePathElement { ReferenceTypeId = UaNodeIds.HasComponent, TargetName = new UaQualifiedName(1, "AuthorizedValue") } } } } }
        }, timeout.Token)).Results![0];
        Assert.That(translated.StatusCode, Is.EqualTo(restrictRoot ? UaStatusCodes.BadUserAccessDenied : UaStatusCodes.BadNoMatch));
        Assert.That(translated.Targets, Is.Null.Or.Empty);
        Volatile.Write(ref allowed, true);
        var restored = (await client.BrowseAsync(new BrowseRequest { NodesToBrowse = new[] { Browse(Root) } }, timeout.Token)).Results![0];
        Assert.That(restored.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(restored.References!.Select(item => item.NodeId.NodeId), Is.EqualTo(new[] { Value, Other }));
    }

    /// <summary>
    /// 完整页、被过滤前缀和末页都保持精确长度与顺序，续点不能重复目标或输出数组空槽。
    /// </summary>
    [TestCase("1111111", 0u, new[] { 7 }, TestName = "BrowsePages_UnlimitedVisible")]
    [TestCase("1111111", 7u, new[] { 7 }, TestName = "BrowsePages_ExactVisible")]
    [TestCase("1111111", 3u, new[] { 3, 3, 1 }, TestName = "BrowsePages_VisibleFinalShortPage")]
    [TestCase("0111111", 0u, new[] { 6 }, TestName = "BrowsePages_HiddenFirstTarget")]
    [TestCase("1110111", 0u, new[] { 6 }, TestName = "BrowsePages_HiddenMiddleTarget")]
    [TestCase("1111110", 0u, new[] { 6 }, TestName = "BrowsePages_HiddenLastTarget")]
    [TestCase("0101010", 2u, new[] { 2, 1 }, TestName = "BrowsePages_FillsAcrossHiddenTargets")]
    [TestCase("1110000", 3u, new[] { 3, 0 }, TestName = "BrowsePages_HiddenFinalPage")]
    [TestCase("0000000", 0u, new[] { 0 }, TestName = "BrowsePages_AllTargetsHidden")]
    [TestCase("", 0u, new[] { 0 }, TestName = "BrowsePages_EmptyReferences")]
    public async Task BrowsePagesPreserveFilteredOrderAndExactLength(string visibility, uint maximum, int[] expectedPageSizes)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = new UaServer
        {
            Authorization = new UaAuthorizationOptions
            { ResolveRoles = _ => Array.Empty<UaNodeId>() }
        };
        server.AddressSpace.AddNode(new UaNode(Root, NodeClass.Object, new UaQualifiedName(1, "AuthorizedRoot"), default));
        var nodes = new UaNodeId[visibility.Length];
        for (var index = 0; index < nodes.Length; index++)
        {
            var name = "PageItem" + index;
            nodes[index] = new UaNodeId(name, 1);
            server.AddressSpace.AddNode(new UaNode(nodes[index], NodeClass.Variable, new UaQualifiedName(1, name),
                new UaLocalizedText(name), UaNodeIds.Int32, new UaDataValue(UaVariant.FromInt32(index)),
                typeDefinition: UaNodeIds.BaseDataVariableType, options: visibility[index] == '1' ? null : Options(PermissionType.Browse)));
            server.AddressSpace.AddReference(Root, UaNodeIds.HasComponent, nodes[index]);
        }
        var expected = nodes.Where((_, index) => visibility[index] == '1').ToArray();
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var page = (await client.BrowseAsync(new BrowseRequest
        {
            RequestedMaxReferencesPerNode = maximum,
            NodesToBrowse = new[] { Browse(Root) }
        }, timeout.Token)).Results!.Single();
        var first = page.References!;
        var firstIds = first.Select(item => item.NodeId.NodeId).ToArray();
        var offset = 0;
        for (var index = 0; index < expectedPageSizes.Length; index++)
        {
            Assert.That(page.StatusCode, Is.EqualTo(UaStatusCodes.Good));
            Assert.That(page.References, Has.Length.EqualTo(expectedPageSizes[index]));
            var references = page.References!;
            Assert.That(references.Select(item => item.NodeId.NodeId),
                Is.EqualTo(expected.Skip(offset).Take(expectedPageSizes[index])));
            foreach (var reference in references)
            {
                Assert.That(reference.ReferenceTypeId, Is.EqualTo(UaNodeIds.HasComponent));
                Assert.That(reference.IsForward, Is.True);
                Assert.That(reference.NodeClass, Is.EqualTo(NodeClass.Variable));
                Assert.That(reference.BrowseName, Is.EqualTo(new UaQualifiedName(1, reference.NodeId.NodeId.StringIdentifier)));
                Assert.That(reference.DisplayName, Is.EqualTo(new UaLocalizedText(reference.NodeId.NodeId.StringIdentifier)));
                Assert.That(reference.TypeDefinition, Is.EqualTo(new UaExpandedNodeId(UaNodeIds.BaseDataVariableType)));
            }
            offset += references.Length;
            if (index == expectedPageSizes.Length - 1)
            {
                Assert.That(page.ContinuationPoint, Is.Null);
                break;
            }
            Assert.That(page.ContinuationPoint, Has.Length.EqualTo(16));
            var continuation = page.ContinuationPoint!;
            page = (await client.BrowseNextAsync(new BrowseNextRequest { ContinuationPoints = new[] { continuation } }, timeout.Token)).Results!.Single();
            var consumed = (await client.BrowseNextAsync(new BrowseNextRequest { ContinuationPoints = new[] { continuation } }, timeout.Token)).Results!.Single();
            Assert.That(consumed.StatusCode, Is.EqualTo(UaStatusCodes.BadContinuationPointInvalid));
        }
        Assert.That(offset, Is.EqualTo(expected.Length));
        var repeated = (await client.BrowseAsync(new BrowseRequest { NodesToBrowse = new[] { Browse(Root) } }, timeout.Token)).Results!.Single();
        Assert.That(repeated.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(repeated.References!.Select(item => item.NodeId.NodeId), Is.EqualTo(expected));
        Assert.That(repeated.ContinuationPoint, Is.Null);
        Assert.That(first.Select(item => item.NodeId.NodeId), Is.EqualTo(firstIds));
    }

    /// <summary>
    /// 在途批次固定原激活上下文，重新激活或撤权后不能泄漏迟到输出，也不能以新身份执行后续方法。
    /// </summary>
    [TestCase(false, TestName = "AuthorizationCall_RolesRevokedWhileAwaiting")]
    [TestCase(true, TestName = "AuthorizationCall_ReactivatedWhileAwaiting")]
    public async Task InFlightMethodBatchCannotAdoptAReplacementIdentity(bool reactivate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var allowed = true;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        await using var server = new UaServer
        {
            Authorization = new UaAuthorizationOptions
            { ResolveRoles = _ => Volatile.Read(ref allowed) ? new[] { Role } : Array.Empty<UaNodeId>() }
        };
        server.AddressSpace.AddNode(new UaNode(Root, NodeClass.Object, new UaQualifiedName(1, "AuthorizedRoot"), default));
        server.AddressSpace.AddMethod(Root, new UaNode(Method, NodeClass.Method, new UaQualifiedName(1, "AuthorizedMethod"), default,
            method: new UaMethod(null, null, async (context, cancellationToken) =>
            {
                Assert.That(context.User!.Value.TokenType, Is.EqualTo(UserTokenType.Anonymous));
                if (Interlocked.Increment(ref calls) == 1)
                {
                    entered.TrySetResult();
                    await resume.Task.WaitAsync(cancellationToken);
                }
                return new CallMethodResult();
            }), options: Options(PermissionType.Call)));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        using var peer = new UaTcpTestPeer();
        await peer.ConnectAsync(endpoint, timeout.Token);
        var request = new CallRequest
        {
            MethodsToCall = new[] { new CallMethodRequest { ObjectId = Root, MethodId = Method },
            new CallMethodRequest { ObjectId = Root, MethodId = Method } }
        };
        var callId = await peer.SendAsync(request, 10, timeout.Token);
        await entered.Task.WaitAsync(timeout.Token);
        try
        {
            if (reactivate)
            {
                var activation = await peer.SendAsync(new ActivateSessionRequest
                { UserIdentityToken = UaMessageEncoding.EncodeExtension(new AnonymousIdentityToken { PolicyId = "anonymous" }) }, 11, timeout.Token);
                var activated = await peer.ReadResponseAsync(timeout.Token);
                Assert.That(activated.RequestId, Is.EqualTo(activation));
                Assert.That(activated.Response.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
            }
            else Volatile.Write(ref allowed, false);
        }
        finally { resume.TrySetResult(); }
        var late = await peer.ReadResponseAsync(timeout.Token);
        Assert.That(late.RequestId, Is.EqualTo(callId));
        Assert.That(calls, Is.EqualTo(1));
        if (reactivate)
        {
            Assert.That(late.Response, Is.TypeOf<ServiceFault>());
            Assert.That(late.Response.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadSessionNotActivated));
        }
        else Assert.That(((CallResponse)late.Response).Results!.Select(item => item.StatusCode),
            Is.EqualTo(new[] { UaStatusCodes.BadUserAccessDenied, UaStatusCodes.BadUserAccessDenied }));
        Volatile.Write(ref allowed, true);
        var nextId = await peer.SendAsync(new CallRequest { MethodsToCall = new[] { request.MethodsToCall[0] } }, 12, timeout.Token);
        var next = await peer.ReadResponseAsync(timeout.Token);
        Assert.That(next.RequestId, Is.EqualTo(nextId));
        Assert.That(((CallResponse)next.Response).Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(calls, Is.EqualTo(2));
    }

    /// <summary>
    /// 四类节点管理在副作用前拒绝，URI父身份不能绕过权限；恢复后同一请求真实提交证明拒绝并非参数无效。
    /// </summary>
    [Test]
    public async Task NodeManagementDenialsPreserveTheModelAndUriParentsCannotBypassAuthorization()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var allowed = true;
        await using var server = new UaServer
        {
            Authorization = new UaAuthorizationOptions
            { ResolveRoles = _ => Volatile.Read(ref allowed) ? new[] { Role } : Array.Empty<UaNodeId>() }
        };
        server.AddressSpace.AddNode(new UaNode(Root, NodeClass.Object, new UaQualifiedName(1, "AuthorizedRoot"), default, options: Options(UaRolePermissions.All)));
        server.AddressSpace.AddNode(Variable(Value, UaRolePermissions.All));
        server.AddressSpace.AddNode(Variable(Other, UaRolePermissions.All));
        server.AddressSpace.AddReference(Root, UaNodeIds.HasComponent, Value);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var newId = new UaNodeId("NewChild", 1);
        var create = new AddNodesRequest
        {
            NodesToAdd = new[] { new AddNodesItem
        {
            ParentNodeId = new UaExpandedNodeId(new UaNodeId(Root.StringIdentifier!), server.ApplicationUri),
            ReferenceTypeId = UaNodeIds.HasComponent, RequestedNewNodeId = new UaExpandedNodeId(newId),
            BrowseName = new UaQualifiedName(1, "NewChild"), NodeClass = NodeClass.Object,
            NodeAttributes = UaMessageEncoding.EncodeExtension(new ObjectAttributes())
        } }
        };
        var add = new AddReferencesRequest
        {
            ReferencesToAdd = new[] { new AddReferencesItem
            { SourceNodeId = Root, ReferenceTypeId = UaNodeIds.HasComponent, IsForward = true, TargetNodeId = new UaExpandedNodeId(Other) } }
        };
        var remove = new DeleteReferencesRequest
        {
            ReferencesToDelete = new[] { new DeleteReferencesItem
            { SourceNodeId = Root, ReferenceTypeId = UaNodeIds.HasComponent, IsForward = true, TargetNodeId = new UaExpandedNodeId(Value), DeleteBidirectional = true } }
        };
        var delete = new DeleteNodesRequest { NodesToDelete = new[] { new DeleteNodesItem { NodeId = Value, DeleteTargetReferences = true } } };
        Volatile.Write(ref allowed, false);
        Assert.That((await client.AddNodesAsync(create, timeout.Token)).Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That((await client.AddReferencesAsync(add, timeout.Token)).Results, Is.EqualTo(new[] { UaStatusCodes.BadUserAccessDenied }));
        Assert.That((await client.DeleteReferencesAsync(remove, timeout.Token)).Results, Is.EqualTo(new[] { UaStatusCodes.BadUserAccessDenied }));
        Assert.That((await client.DeleteNodesAsync(delete, timeout.Token)).Results, Is.EqualTo(new[] { UaStatusCodes.BadUserAccessDenied }));
        Assert.That(server.AddressSpace.TryGetNode(newId, out _), Is.False);
        Assert.That(server.AddressSpace.TryGetNode(Value, out var retained), Is.True);
        Assert.That(retained!.Read(UaAttributeIds.Value).Value!.Value.GetInt32(), Is.EqualTo(42));
        Assert.That(server.AddressSpace.Browse(Browse(Root)).Select(item => item.NodeId.NodeId), Is.EqualTo(new[] { Value }));
        Volatile.Write(ref allowed, true);
        Assert.That((await client.AddNodesAsync(create, timeout.Token)).Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That((await client.AddReferencesAsync(add, timeout.Token)).Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Assert.That((await client.DeleteReferencesAsync(remove, timeout.Token)).Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Assert.That((await client.DeleteNodesAsync(delete, timeout.Token)).Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Assert.That(server.AddressSpace.TryGetNode(Value, out _), Is.False);
        Assert.That(server.AddressSpace.TryGetNode(newId, out _), Is.True);
        Assert.That(server.AddressSpace.Browse(Browse(Root)).Select(item => item.NodeId.NodeId), Is.EqualTo(new[] { newId, Other }));
    }

    /// <summary>
    /// 删除并重建浏览根身份后旧续点不能读取前一实例的关系，新实例仍可正常浏览。
    /// </summary>
    [Test]
    public async Task BrowseContinuationDoesNotFollowARecreatedRoot()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = new UaServer { Authorization = new UaAuthorizationOptions { ResolveRoles = _ => new[] { Role } } };
        server.AddressSpace.AddNode(new UaNode(Root, NodeClass.Object, new UaQualifiedName(1, "AuthorizedRoot"), default));
        server.AddressSpace.AddNode(Variable(Value, PermissionType.Read | PermissionType.Browse));
        server.AddressSpace.AddNode(Variable(Other, PermissionType.Read | PermissionType.Browse));
        server.AddressSpace.AddReference(Root, UaNodeIds.HasComponent, Value);
        server.AddressSpace.AddReference(Root, UaNodeIds.HasComponent, Other);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var first = (await client.BrowseAsync(new BrowseRequest
        {
            RequestedMaxReferencesPerNode = 1,
            NodesToBrowse = new[] { Browse(Root) }
        }, timeout.Token)).Results![0];
        Assert.That(first.ContinuationPoint, Has.Length.EqualTo(16));
        Assert.That(server.AddressSpace.DeleteNode(new DeleteNodesItem { NodeId = Root, DeleteTargetReferences = true }), Is.EqualTo(UaStatusCodes.Good));
        server.AddressSpace.AddNode(new UaNode(Root, NodeClass.Object, new UaQualifiedName(1, "Replacement"), default));
        var stale = (await client.BrowseNextAsync(new BrowseNextRequest { ContinuationPoints = new[] { first.ContinuationPoint! } }, timeout.Token)).Results![0];
        Assert.That(stale.StatusCode, Is.EqualTo(UaStatusCodes.BadContinuationPointInvalid));
        Assert.That(stale.References, Is.Null.Or.Empty);
        var current = (await client.BrowseAsync(new BrowseRequest { NodesToBrowse = new[] { Browse(Root) } }, timeout.Token)).Results![0];
        Assert.That(current.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(current.References, Is.Empty);
    }

    /// <summary>
    /// 失败用户名激活保留旧权限、续点与缓存，成功切换后同时退休旧代，重新授予只产生当前主体的新初值。
    /// </summary>
    [Test]
    public async Task FailedAndSuccessfulIdentityChangesHaveDifferentQueueAndContinuationEffects()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var fixture = new SecurityHandshakeFixture();
        const MessageSecurityMode mode = MessageSecurityMode.SignAndEncrypt;
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, fixture.Clock)
        {
            Security = fixture.ServerOptions(mode),
            UserNameValidator = (name, password) => name is "operator" or "guest" && password.SequenceEqual("password"u8),
            Authorization = new UaAuthorizationOptions { ResolveRoles = user => user.Subject == "operator" ? new[] { Role } : Array.Empty<UaNodeId>() }
        };
        server.AddressSpace.AddNode(new UaNode(Root, NodeClass.Object, new UaQualifiedName(1, "Root"), default));
        server.AddressSpace.AddNode(Variable(Value, PermissionType.Read | PermissionType.Browse));
        server.AddressSpace.AddNode(Variable(Other, PermissionType.Read | PermissionType.Browse));
        server.AddressSpace.AddReference(Root, UaNodeIds.HasComponent, Value);
        server.AddressSpace.AddReference(Root, UaNodeIds.HasComponent, Other);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        using var peer = new UaSecureTestPeer(fixture, mode);
        await peer.ConnectAsync(endpoint, timeout.Token);
        var created = (CreateSessionResponse)await peer.RequestAsync(new CreateSessionRequest
        {
            ClientDescription = new ApplicationDescription { ApplicationUri = SecurityHandshakeFixture.ClientUri },
            ClientCertificate = fixture.ClientOptions(mode).ApplicationCertificateChain.ToArray(),
            ClientNonce = RandomNumberGenerator.GetBytes(UaBasic256Sha256Parameters.SessionNonceLength),
            RequestedSessionTimeout = 30000
        }, timeout.Token);
        peer.AuthenticationToken = created.AuthenticationToken;
        var activated = (ActivateSessionResponse)await peer.RequestAsync(Activation(fixture, created, created.ServerNonce!, "operator", "password"), timeout.Token);
        Assert.That(activated.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        var subscription = (CreateSubscriptionResponse)await peer.RequestAsync(new CreateSubscriptionRequest
        { RequestedPublishingInterval = 20, RequestedMaxKeepAliveCount = 10, RequestedLifetimeCount = 300, PublishingEnabled = true }, timeout.Token);
        var monitored = (CreateMonitoredItemsResponse)await peer.RequestAsync(new CreateMonitoredItemsRequest
        {
            SubscriptionId = subscription.SubscriptionId,
            TimestampsToReturn = TimestampsToReturn.Both,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest { ItemToMonitor = new ReadValueId { NodeId = Value, AttributeId = UaAttributeIds.Value },
                MonitoringMode = MonitoringMode.Reporting, RequestedParameters = new MonitoringParameters { ClientHandle = 1, QueueSize = 4, SamplingInterval = 20, DiscardOldest = true } } }
        }, timeout.Token);
        Assert.That(monitored.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var sent = (PublishResponse)await peer.RequestAsync(new PublishRequest(), timeout.Token);
        Assert.That(((DataChangeNotification)UaMessageEncoding.DecodeExtension(sent.NotificationMessage.NotificationData!.Single())!).MonitoredItems!.Single().Value.Value!.Value.GetInt32(), Is.EqualTo(42));
        var first = ((BrowseResponse)await peer.RequestAsync(new BrowseRequest
        {
            RequestedMaxReferencesPerNode = 1,
            NodesToBrowse = new[] { Browse(Root) }
        }, timeout.Token)).Results![0];
        Assert.That(first.ContinuationPoint, Has.Length.EqualTo(16));
        var failed = await peer.RequestAsync(Activation(fixture, created, activated.ServerNonce!, "guest", "wrong"), timeout.Token);
        Assert.That(failed.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        var replay = await peer.RequestAsync(new RepublishRequest
        {
            SubscriptionId = subscription.SubscriptionId,
            RetransmitSequenceNumber = sent.NotificationMessage.SequenceNumber
        }, timeout.Token);
        Assert.That(replay.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(((RepublishResponse)replay).NotificationMessage.NotificationData![0].Body, Is.EqualTo(sent.NotificationMessage.NotificationData![0].Body));
        var second = ((BrowseNextResponse)await peer.RequestAsync(new BrowseNextRequest { ContinuationPoints = new[] { first.ContinuationPoint! } }, timeout.Token)).Results![0];
        Assert.That(second.References!.Single().NodeId.NodeId, Is.EqualTo(Other));
        first = ((BrowseResponse)await peer.RequestAsync(new BrowseRequest
        {
            RequestedMaxReferencesPerNode = 1,
            NodesToBrowse = new[] { Browse(Root) }
        }, timeout.Token)).Results![0];
        var guest = (ActivateSessionResponse)await peer.RequestAsync(Activation(fixture, created, activated.ServerNonce!, "guest", "password"), timeout.Token);
        Assert.That(guest.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        var denied = ((ReadResponse)await peer.RequestAsync(ReadValue(), timeout.Token)).Results![0];
        Assert.That(denied.StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(denied.Value, Is.Null);
        Assert.That((await peer.RequestAsync(new RepublishRequest
        {
            SubscriptionId = subscription.SubscriptionId,
            RetransmitSequenceNumber = sent.NotificationMessage.SequenceNumber
        }, timeout.Token)).ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.BadMessageNotAvailable));
        Assert.That(((BrowseNextResponse)await peer.RequestAsync(new BrowseNextRequest { ContinuationPoints = new[] { first.ContinuationPoint! } }, timeout.Token)).Results![0].StatusCode,
            Is.EqualTo(UaStatusCodes.BadContinuationPointInvalid));
        var restored = await peer.RequestAsync(Activation(fixture, created, guest.ServerNonce!, "operator", "password"), timeout.Token);
        Assert.That(restored.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        var current = (PublishResponse)await peer.RequestAsync(new PublishRequest(), timeout.Token);
        Assert.That(((DataChangeNotification)UaMessageEncoding.DecodeExtension(current.NotificationMessage.NotificationData!.Single())!).MonitoredItems!.Single().Value.Value!.Value.GetInt32(), Is.EqualTo(42));
    }

    /// <summary>
    /// 应用签名由BCL独立计算，密码令牌只负责合法凭据输入，测试目标是激活后授权和代次提交。
    /// </summary>
    private static ActivateSessionRequest Activation(SecurityHandshakeFixture fixture, CreateSessionResponse created, byte[] nonce, string user, string password)
    {
        using var applicationKey = fixture.ClientCertificate.GetRSAPrivateKey()!;
        using var receiver = fixture.ServerCertificate.GetRSAPublicKey()!;
        return new ActivateSessionRequest
        {
            ClientSignature = new SignatureData
            {
                Algorithm = UaBasic256Sha256Parameters.AsymmetricSignatureUri,
                Signature = applicationKey.SignData(created.ServerCertificate!.Concat(nonce).ToArray(), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            },
            UserIdentityToken = UaMessageEncoding.EncodeExtension(UaUserNameToken.Encrypt(new UaUserNameIdentity
            { UserName = user, PasswordUtf8 = System.Text.Encoding.UTF8.GetBytes(password) },
                new UserTokenPolicy { PolicyId = "username", SecurityPolicyUri = UaSecurityPolicies.Basic256Sha256 },
                UaRsaSecurityPolicies.Basic256Sha256, receiver, nonce, MessageSecurityMode.SignAndEncrypt))
        };
    }

    /// <summary>
    /// 按类型声明调用实例时实际实例方法决定执行与授权，声明权限不能代替实例权限，迟到结果仍复查实际目标。
    /// </summary>
    [TestCase(false, TestName = "AuthorizationMethod_InstanceOverridesDeclaration")]
    [TestCase(true, TestName = "AuthorizationMethod_InstanceRevokedDuringCall")]
    public async Task InheritedMethodCallsAuthorizeAndInvokeTheActualInstanceMethod(bool revokeDuringCall)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var type = new UaNodeId("AuthorizedMethodType", 1);
        var declaration = new UaNodeId("DeclaredMethod", 1);
        var actual = new UaNodeId("InstanceMethod", 1);
        var declarationRole = new UaNodeId("declaration-call-role", 1);
        var instanceRole = new UaNodeId("instance-call-role", 1);
        var instanceAllowed = false;
        var declaredCalls = 0;
        var actualCalls = 0;
        UaNodeId observedMethod = default;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new UaServer
        {
            Authorization = new UaAuthorizationOptions
            { ResolveRoles = _ => Volatile.Read(ref instanceAllowed) ? new[] { instanceRole } : new[] { declarationRole } }
        };
        server.AddressSpace.AddNode(new UaNode(type, NodeClass.ObjectType, new UaQualifiedName(1, "AuthorizedMethodType"), default));
        server.AddressSpace.AddReference(UaNodeIds.BaseObjectType, UaNodeIds.HasSubtype, type);
        server.AddressSpace.AddNode(new UaNode(Root, NodeClass.Object, new UaQualifiedName(1, "Instance"), default, typeDefinition: type));
        server.AddressSpace.AddMethod(type, new UaNode(declaration, NodeClass.Method, new UaQualifiedName(1, "Execute"), default,
            method: new UaMethod(null, null, (_, _) =>
            {
                Interlocked.Increment(ref declaredCalls);
                return ValueTask.FromResult(new CallMethodResult { OutputArguments = Array.Empty<UaVariant>() });
            }), options: new UaNodeOptions { RolePermissions = new[] { new RolePermissionType { RoleId = declarationRole, Permissions = PermissionType.Call } } }));
        server.AddressSpace.AddMethod(Root, new UaNode(actual, NodeClass.Method, new UaQualifiedName(1, "Execute"), default,
            method: new UaMethod(null, null, async (context, token) =>
            {
                Interlocked.Increment(ref actualCalls);
                observedMethod = context.MethodId;
                entered.TrySetResult();
                if (revokeDuringCall) await resume.Task.WaitAsync(token);
                return new CallMethodResult { OutputArguments = Array.Empty<UaVariant>() };
            }), options: new UaNodeOptions { RolePermissions = new[] { new RolePermissionType { RoleId = instanceRole, Permissions = PermissionType.Call } } }));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var direct = await client.CallAsync(new CallRequest { MethodsToCall = new[] { new CallMethodRequest { ObjectId = type, MethodId = declaration } } }, timeout.Token);
        Assert.That(direct.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(declaredCalls, Is.EqualTo(1));
        var request = new CallRequest { MethodsToCall = new[] { new CallMethodRequest { ObjectId = Root, MethodId = declaration } } };
        var denied = (await client.CallAsync(request, timeout.Token)).Results![0];
        Assert.That(denied.StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(denied.OutputArguments, Is.Null.Or.Empty);
        Assert.That(declaredCalls, Is.EqualTo(1));
        Assert.That(actualCalls, Is.Zero);
        Volatile.Write(ref instanceAllowed, true);
        var pending = client.CallAsync(request, timeout.Token).AsTask();
        if (revokeDuringCall)
        {
            await entered.Task.WaitAsync(timeout.Token);
            Volatile.Write(ref instanceAllowed, false);
            resume.TrySetResult();
            Assert.That((await pending).Results![0].StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
            Volatile.Write(ref instanceAllowed, true);
            Assert.That((await client.CallAsync(request, timeout.Token)).Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        }
        else Assert.That((await pending).Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(declaredCalls, Is.EqualTo(1));
        Assert.That(actualCalls, Is.EqualTo(revokeDuringCall ? 2 : 1));
        Assert.That(observedMethod, Is.EqualTo(actual));
    }

    /// <summary>
    /// 所有身份切换后的读都经过实际服务分派，不直接观察连接私有字段。
    /// </summary>
    private static ReadRequest ReadValue() => new() { NodesToRead = new[] { new ReadValueId { NodeId = Value, AttributeId = UaAttributeIds.Value } } };

    /// <summary>
    /// 权限默认保持不变，只有本测试显式声明的节点才要求宿主附加角色。
    /// </summary>
    private static UaNodeOptions Options(PermissionType permissions) => new()
    { RolePermissions = new[] { new RolePermissionType { RoleId = Role, Permissions = permissions } } };

    /// <summary>
    /// 独立变量值精确可读写，被拒绝的写操作能够通过宿主读回观察副作用。
    /// </summary>
    private static UaNode Variable(UaNodeId id, PermissionType permissions) => new(id, NodeClass.Variable,
        new UaQualifiedName(1, id.StringIdentifier), default, UaNodeIds.Int32, new UaDataValue(UaVariant.FromInt32(42)), writable: true, options: Options(permissions));

    /// <summary>
    /// 正向组件浏览只选择测试的业务子节点，避免无关标准关系影响分页断言。
    /// </summary>
    private static BrowseDescription Browse(UaNodeId id) => new()
    { NodeId = id, BrowseDirection = BrowseDirection.Forward, ReferenceTypeId = UaNodeIds.HasComponent, ResultMask = UaBrowseResultMasks.All };
}
