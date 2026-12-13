using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 真实Foundation TCP和会话核对Part17方法、结构正文、逐项状态、加密及角色，不以目录内存调用代替线合同。
/// </summary>
public sealed class AliasNameTransportTests
{
    /// <summary>
    /// 测试分类和目标均采用应用命名空间的稳定具名身份。
    /// </summary>
    private static readonly UaNodeId Category = new("alias-tcp-category", 1), Target = new("alias-tcp-value", 1);

    /// <summary>
    /// 查询、详细查询和增删都经过源生成客户端；类型方法解析到实例，错误批次不损坏同一会话的后继业务。
    /// </summary>
    [Test]
    public async Task AllFourMethodsRoundTripExactSignaturesTargetsStatusesAndVersions()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = new UaServer();
        server.AddressSpace.AddNode(new UaNode(Target, NodeClass.Variable, new(1, "Value"), new("Value"), UaNodeIds.Int32, new(UaVariant.FromInt32(57))));
        server.Aliases.AddCategory(new() { Id = Category, BrowseName = new(1, "Plant"), RequireSecurityAdminForMutations = false });
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token); await client.OpenSessionAsync(timeout.Token);
        var aliases = new UaAliasNamesClient(client);
        var browse = await client.BrowseAsync(new()
        {
            NodesToBrowse = new[] { new BrowseDescription { NodeId = Category,
            ReferenceTypeId = UaNodeIds.HasComponent, BrowseDirection = BrowseDirection.Forward, ResultMask = UaBrowseResultMasks.All } }
        }, timeout.Token);
        Assert.That(browse.Results!.Single().References!.Select(item => item.BrowseName.Name),
            Is.EquivalentTo(new[] { "FindAlias", "FindAliasVerbose", "AddAliasesToCategory", "DeleteAliasesFromCategory" }));
        var signature = await client.ReadAsync(new()
        {
            NodesToRead = new[] { new ReadValueId {
            NodeId = UaNodeIds.AliasNameCategoryTypeAddAliasesToCategoryInputArguments, AttributeId = UaAttributeIds.Value } }
        }, timeout.Token);
        var arguments = (UaExtensionObject[])signature.Results!.Single().Value!.Value.Value!;
        Assert.That(arguments.Select(item => (Argument)UaMessageEncoding.DecodeExtension(item)!).Select(item => (item.Name, item.DataType, item.ValueRank)), Is.EqualTo(new[] {
            ("AliasNames", UaNodeIds.String, UaValueRanks.OneDimension), ("TargetNodes", UaNodeIds.ExpandedNodeId, UaValueRanks.OneDimension),
            ("TargetServers", UaNodeIds.String, UaValueRanks.OneDimension), ("TargetReferenceType", UaNodeIds.NodeId, UaValueRanks.Scalar) }));
        var target = new UaExpandedNodeId(Target);
        var added = await aliases.AddAliasesToCategoryAsync(Category, new[] { "温度😀", "温度😀", "" }, new[] { target, target, target }, Array.Empty<string>(), UaNodeIds.AliasFor, timeout.Token);
        Assert.That(added, Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.BadBrowseNameDuplicated, UaStatusCodes.BadBrowseNameInvalid }));
        var version = server.Aliases.GetLastChange(Category);
        var found = await aliases.FindAliasAsync(UaNodeIds.Aliases, "温度_", UaNodeIds.NonHierarchicalReferences, timeout.Token);
        Assert.That(found.Single().AliasName, Is.EqualTo(new UaQualifiedName(1, "温度😀")));
        Assert.That(found[0].ReferencedNodes, Is.EqualTo(new[] { target }));
        var verbose = await aliases.FindAliasVerboseAsync(Category, "%", UaNodeIds.AliasFor, timeout.Token);
        Assert.That(verbose.Single().AliasNameCategoryId, Is.EqualTo(Category));
        Assert.That(verbose[0].ReferencedNodes, Is.EqualTo(new[] { target })); Assert.That(verbose[0].ServerUris, Is.EqualTo(new[] { "" }));
        var invalid = await client.CallAsync(new()
        {
            MethodsToCall = new[] {
            new CallMethodRequest { ObjectId = Category, MethodId = UaNodeIds.AliasNameCategoryTypeFindAlias },
            new CallMethodRequest { ObjectId = Category, MethodId = UaNodeIds.AliasNameCategoryTypeFindAlias,
                InputArguments = new[] { UaVariant.FromInt32(1), new UaVariant(UaBuiltInType.NodeId, UaNodeIds.AliasFor) } },
            new CallMethodRequest { ObjectId = UaNodeIds.AliasNameCategoryType, MethodId = UaNodeIds.AliasNameCategoryTypeFindAlias,
                InputArguments = new[] { new UaVariant(UaBuiltInType.String, "%"), new UaVariant(UaBuiltInType.NodeId, UaNodeIds.AliasFor) } }
        }
        }, timeout.Token);
        Assert.That(invalid.Results!.Select(item => item.StatusCode), Is.EqualTo(new[] {
            UaStatusCodes.BadArgumentsMissing, UaStatusCodes.BadInvalidArgument, UaStatusCodes.BadNotExecutable }));
        Assert.That(invalid.Results![1].InputArgumentResults, Is.EqualTo(new[] { UaStatusCodes.BadTypeMismatch, UaStatusCodes.Good }));
        var mismatch = await Assert.ThrowsAsync<UaException>(async () => await aliases.AddAliasesToCategoryAsync(Category,
            new[] { "bad" }, Array.Empty<UaExpandedNodeId>(), Array.Empty<string>(), UaNodeIds.AliasFor, timeout.Token));
        Assert.That(mismatch!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidArgument));
        Assert.That(server.Aliases.GetLastChange(Category), Is.EqualTo(version));
        Assert.That(await aliases.DeleteAliasesFromCategoryAsync(Category, new[] { "温度😀", "温度😀" }, new[] { target, target }, timeout.Token),
            Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.BadNotFound }));
        Assert.That(server.Aliases.GetLastChange(Category), Is.EqualTo(version + 1));
        Assert.That(await aliases.FindAliasAsync(Category, "%", default, timeout.Token), Is.Empty);
        Assert.That(await aliases.AddAliasesToCategoryAsync(Category, new[] { "recovered" }, new[] { target }, Array.Empty<string>(), UaNodeIds.AliasFor, timeout.Token), Is.All.EqualTo(UaStatusCodes.Good));
        var read = await client.ReadAsync(new() { NodesToRead = new[] { new ReadValueId { NodeId = Target, AttributeId = UaAttributeIds.Value } } }, timeout.Token);
        Assert.That(read.Results!.Single().Value!.Value.GetInt32(), Is.EqualTo(57));
    }

    /// <summary>
    /// 默认变更要求加密且有SecurityAdmin，签名通道不能绕过加密限制；动态撤权立即生效且查询仍可使用。
    /// </summary>
    [TestCase(MessageSecurityMode.Sign)]
    [TestCase(MessageSecurityMode.SignAndEncrypt)]
    public async Task DefaultMutationsRequireEncryptionAndCurrentSecurityAdminRole(MessageSecurityMode mode)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20)); using var fixture = new SecurityHandshakeFixture();
        var roles = new[] { UaNodeIds.WellKnownRoleSecurityAdmin };
        await using var server = new UaServer(SecurityHandshakeFixture.ServerUri, fixture.Clock)
        {
            Security = fixture.ServerOptions(mode),
            Authorization = new UaAuthorizationOptions { ResolveRoles = _ => Volatile.Read(ref roles) }
        };
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient { ApplicationUri = SecurityHandshakeFixture.ClientUri, TimeProvider = fixture.Clock, Security = fixture.ClientOptions(mode) };
        await client.ConnectAsync(endpoint, timeout.Token); await client.OpenSessionAsync(timeout.Token);
        var aliases = new UaAliasNamesClient(client); var target = new UaExpandedNodeId(Target);
        if (mode == MessageSecurityMode.Sign)
        {
            var denied = await Assert.ThrowsAsync<UaException>(async () => await aliases.AddAliasesToCategoryAsync(UaNodeIds.TagVariables,
                new[] { "protected" }, new[] { target }, Array.Empty<string>(), UaNodeIds.AliasFor, timeout.Token));
            Assert.That(denied!.StatusCode, Is.EqualTo(UaStatusCodes.BadSecurityModeInsufficient));
            Assert.That(server.Aliases.GetLastChange(UaNodeIds.TagVariables), Is.Zero);
        }
        else
        {
            Assert.That(await aliases.AddAliasesToCategoryAsync(UaNodeIds.TagVariables, new[] { "protected" }, new[] { target }, Array.Empty<string>(), UaNodeIds.AliasFor, timeout.Token),
                Is.EqualTo(new[] { UaStatusCodes.Good }));
            Volatile.Write(ref roles, Array.Empty<UaNodeId>());
            var denied = await Assert.ThrowsAsync<UaException>(async () => await aliases.DeleteAliasesFromCategoryAsync(UaNodeIds.TagVariables, new[] { "protected" }, new[] { target }, timeout.Token));
            Assert.That(denied!.StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
            Assert.That((await aliases.FindAliasAsync(UaNodeIds.TagVariables, "%", default, timeout.Token)).Single().ReferencedNodes, Is.EqualTo(new[] { target }));
            Volatile.Write(ref roles, new[] { UaNodeIds.WellKnownRoleSecurityAdmin });
            Assert.That(await aliases.DeleteAliasesFromCategoryAsync(UaNodeIds.TagVariables, new[] { "protected" }, new[] { target }, timeout.Token), Is.EqualTo(new[] { UaStatusCodes.Good }));
        }
        Assert.That(await aliases.FindAliasAsync(UaNodeIds.TagVariables, "%", default, timeout.Token), Is.Empty);
    }
}
