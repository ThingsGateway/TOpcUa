using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>公开客户端在真实字段目录上拒绝坏响应，精确归还分页并保持取消、状态和所有权。</summary>
public sealed class NamespaceMetadataClientTests
{
    /// <summary>属性目录使用任意业务对象名，Find必须读取NamespaceUri而不是猜测BrowseName。</summary>
    private static readonly UaNodeId Root = new("unrelated-object-name", 1);
    /// <summary>URI大小写敏感且与对象名称不同，明确区分找到和未找到。</summary>
    private const string ModelUri = "urn:namespace:client";

    /// <summary>完整和最小模型均可读取，源生成投影保留UInt32、UTC、IdType及角色正文；修改返回值不污染后续读取。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task ClientFindsByUriAndReadsExactOwnedMandatoryAndOptionalFields(bool optional)
    {
        await using var server = new UaServer(); server.AddressSpace.RegisterNamespace(ModelUri);
        server.NamespaceMetadata.Set(new()
        {
            NamespaceUri = ModelUri,
            NamespaceVersion = "client-version",
            NamespacePublicationDate = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
            StaticNodeIdTypes = new[] { IdType.Numeric, IdType.Guid },
            StaticNumericNodeIdRange = new[] { "2147483648:4294967295" },
            DefaultRolePermissions = optional ? new[] { new RolePermissionType { RoleId = UaNodeIds.WellKnownRoleAnonymous, Permissions = PermissionType.Read } } : null,
            DefaultUserRolePermissions = optional ? Array.Empty<RolePermissionType>() : null,
            DefaultAccessRestrictions = optional ? 0 : null,
            ConfigurationVersion = optional ? uint.MaxValue : null,
            ModelVersion = optional ? "1.2.3-rc.1+build.5" : null
        }, Root);
        var client = Client(server);
        Assert.That(await client.FindAsync(ModelUri), Is.EqualTo(Root)); Assert.That((await client.FindAsync(ModelUri.ToUpperInvariant())).IsNull, Is.True);
        var result = await client.ReadAsync(Root);
        Assert.That(result.NamespaceUri, Is.EqualTo(ModelUri)); Assert.That(result.NamespaceVersion, Is.EqualTo("client-version"));
        Assert.That(result.NamespacePublicationDate, Is.EqualTo(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)));
        Assert.That(result.StaticNodeIdTypes, Is.EqualTo(new[] { IdType.Numeric, IdType.Guid }));
        Assert.That(result.StaticNumericNodeIdRange, Is.EqualTo(new[] { "2147483648:4294967295" }));
        Assert.That(result.ConfigurationVersion, Is.EqualTo(optional ? uint.MaxValue : (uint?)null));
        Assert.That(result.ModelVersion, Is.EqualTo(optional ? "1.2.3-rc.1+build.5" : null));
        Assert.That(result.DefaultUserRolePermissions, optional ? Is.Empty : Is.Null);
        result.StaticNumericNodeIdRange[0] = "changed";
        if (result.DefaultRolePermissions != null) result.DefaultRolePermissions[0].Permissions = 0;
        var again = await client.ReadAsync(Root);
        Assert.That(again.StaticNumericNodeIdRange[0], Is.EqualTo("2147483648:4294967295"));
        if (optional) Assert.That(again.DefaultRolePermissions![0].Permissions, Is.EqualTo(PermissionType.Read));
    }

    /// <summary>缺失必选、重复属性、远程身份及错误形状不能被成功服务头掩盖，失败后同一客户端仍可读取正常模型。</summary>
    [TestCase("missing")]
    [TestCase("duplicate")]
    [TestCase("remote")]
    [TestCase("wrong-namespace")]
    [TestCase("header")]
    [TestCase("count")]
    [TestCase("null-value")]
    [TestCase("scalar-array")]
    [TestCase("array-scalar")]
    [TestCase("matrix")]
    [TestCase("wrong-type")]
    [TestCase("wrong-storage")]
    [TestCase("unknown-kind")]
    [TestCase("invalid-permission")]
    public async Task MalformedMetadataIsRejectedAndTheNextReadRecovers(string fault)
    {
        await using var server = new UaServer(); server.AddressSpace.RegisterNamespace(ModelUri);
        server.NamespaceMetadata.Set(new() { NamespaceUri = ModelUri, DefaultRolePermissions = Array.Empty<RolePermissionType>() }, Root);
        var corrupt = true;
        var client = Client(server, (request, response) =>
        {
            if (!corrupt) return response;
            if (response is BrowseResponse browse)
            {
                var fields = browse.Results![0].References!;
                if (fault == "missing") browse.Results[0].References = fields.Where(item => item.BrowseName.Name != "NamespaceUri").ToArray();
                if (fault == "duplicate") browse.Results[0].References = fields.Append(fields[0]).ToArray();
                if (fault == "remote") fields[0].NodeId = new UaExpandedNodeId(fields[0].NodeId.NodeId, ServerIndex: 1);
                if (fault == "wrong-namespace") fields[0].BrowseName = new(1, fields[0].BrowseName.Name);
                if (fault == "header") browse.ResponseHeader = null!;
                return response;
            }
            if (response is not ReadResponse read) return response;
            var original = read.Results!;
            if (fault == "count") { read.Results = original[..^1]; return read; }
            if (fault == "null-value") { original[0] = default; return read; }
            if (fault == "invalid-permission")
            {
                var index = Array.FindIndex(((ReadRequest)request).NodesToRead!, item => server.AddressSpace.TryGetNode(item.NodeId, out var node) && node!.BrowseName.Name == "DefaultRolePermissions");
                original[index] = new(new(UaBuiltInType.ExtensionObject, new[] { UaMessageEncoding.EncodeExtension(new RolePermissionType()) }, true)); return read;
            }
            var field = fault is "array-scalar" or "matrix" or "unknown-kind" ? "StaticNodeIdTypes" : "NamespaceUri";
            var target = Array.FindIndex(((ReadRequest)request).NodesToRead!, item => server.AddressSpace.TryGetNode(item.NodeId, out var node) && node!.BrowseName.Name == field);
            var value = original[target].Value!.Value;
            original[target] = new(value with
            {
                Type = fault == "wrong-type" ? UaBuiltInType.Int32 : value.Type,
                IsArray = fault == "scalar-array" || fault != "array-scalar" && value.IsArray,
                Dimensions = fault == "matrix" ? new[] { 0 } : null,
                Value = fault == "wrong-storage" ? 17 : fault == "unknown-kind" ? new[] { -1 } : value.Value
            });
            return read;
        });
        Assert.That((await Assert.ThrowsAsync<UaException>(async () => await client.ReadAsync(Root)))!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        corrupt = false; Assert.That((await client.ReadAsync(Root)).NamespaceUri, Is.EqualTo(ModelUri));
    }

    /// <summary>首包或续页取消均归还新收到的准确续点，收尾不用已取消令牌，后续正常分页仍成功。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task CancellationReleasesTheActualContinuationPointAndRejectsLateSuccess(bool cancelOnNext)
    {
        using var cancellation = new CancellationTokenSource(); var calls = 0; var released = new List<byte[]>();
        var first = new byte[] { 1 }; var next = new byte[] { 2 };
        var client = new UaNamespaceMetadataClient(new UaTypeDiscoveryTransport((request, token) =>
        {
            calls++;
            if (request is BrowseNextRequest { ReleaseContinuationPoints: true } release)
            {
                Assert.That(token.IsCancellationRequested, Is.False); released.Add(release.ContinuationPoints![0]!);
                return Task.FromResult<IUaServiceResponse>(new BrowseNextResponse { ResponseHeader = new(), Results = new[] { new BrowseResult() } });
            }
            if (!cancelOnNext || request is BrowseNextRequest) cancellation.Cancel();
            var page = new BrowseResult { ContinuationPoint = request is BrowseRequest ? first : next, References = Array.Empty<ReferenceDescription>() };
            return Task.FromResult<IUaServiceResponse>(request is BrowseRequest ? new BrowseResponse { ResponseHeader = new(), Results = new[] { page } }
                : new BrowseNextResponse { ResponseHeader = new(), Results = new[] { page } });
        }));
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await client.ReadAsync(Root, cancellation.Token));
        Assert.That(released, Has.Count.EqualTo(1)); Assert.That(released[0], Is.EqualTo(cancelOnNext ? next : first));
        Assert.That(calls, Is.EqualTo(cancelOnNext ? 3 : 2));
    }

    /// <summary>目录预算最后一项可读取，超过一项就明确失败并释放续点，不能截断冒充完整查找。</summary>
    [TestCase(1)]
    [TestCase(2)]
    public async Task BrowseBudgetAndFailuresPreserveExactStatusesAndReleaseTokens(int limit)
    {
        var releaseCount = 0;
        var client = new UaNamespaceMetadataClient(new UaTypeDiscoveryTransport((request, _) =>
        {
            if (request is BrowseNextRequest { ReleaseContinuationPoints: true })
            { releaseCount++; return Task.FromResult<IUaServiceResponse>(new BrowseNextResponse { ResponseHeader = new(), Results = new[] { new BrowseResult() } }); }
            return Task.FromResult<IUaServiceResponse>(new BrowseResponse
            {
                ResponseHeader = new(),
                Results = new[] { new BrowseResult {
                StatusCode = limit == 1 ? UaStatusCodes.Good : UaStatusCodes.BadUserAccessDenied,
                ContinuationPoint = new byte[] { 7 }, References = new[] { Reference(), Reference() } } }
            });
        }), maximumNamespaces: limit);
        var exception = await Assert.ThrowsAsync<UaException>(async () => await client.FindAsync(ModelUri));
        Assert.That(exception!.StatusCode, Is.EqualTo(limit == 1 ? UaStatusCodes.BadEncodingLimitsExceeded : UaStatusCodes.BadUserAccessDenied));
        Assert.That(releaseCount, Is.EqualTo(1));
    }

    /// <summary>无限空页仍有工作预算，达到64页后释放当前续点，不能被空结果绕过限制。</summary>
    [Test]
    public async Task EndlessEmptyPagesStopAtThePageBudgetAndReleaseTheLastToken()
    {
        var pages = 0; var releases = 0;
        var client = new UaNamespaceMetadataClient(new UaTypeDiscoveryTransport((request, _) =>
        {
            if (request is BrowseNextRequest { ReleaseContinuationPoints: true })
            { releases++; return Task.FromResult<IUaServiceResponse>(new BrowseNextResponse { ResponseHeader = new(), Results = new[] { new BrowseResult() } }); }
            pages++; var result = new[] { new BrowseResult { ContinuationPoint = new byte[] { (byte)pages } } };
            return Task.FromResult<IUaServiceResponse>(request is BrowseRequest ? new BrowseResponse { ResponseHeader = new(), Results = result }
                : new BrowseNextResponse { ResponseHeader = new(), Results = result });
        }));
        Assert.That((await Assert.ThrowsAsync<UaException>(async () => await client.ReadAsync(Root)))!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(pages, Is.EqualTo(64)); Assert.That(releases, Is.EqualTo(1));
    }

    /// <summary>无输入的导出方法拒绝逐输入状态或诊断。后续合法响应可正常完成，已发送的导出只执行一次。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task ExportRejectsUnexpectedInputResultsWithoutReplaying(bool diagnostics)
    {
        var calls = 0;
        var client = new UaNamespaceMetadataClient(new UaTypeDiscoveryTransport((request, _) =>
        {
            var call = ((CallRequest)request).MethodsToCall!.Single();
            Assert.That(call.ObjectId, Is.EqualTo(Root));
            Assert.That(call.MethodId, Is.EqualTo(UaNodeIds.AddressSpaceFileTypeExportNamespace));
            Assert.That(call.InputArguments, Is.Empty);
            var result = new CallMethodResult();
            if (++calls == 1)
            {
                if (diagnostics) result.InputArgumentDiagnosticInfos = [new()];
                else result.InputArgumentResults = [UaStatusCodes.Good];
            }
            return Task.FromResult<IUaServiceResponse>(new CallResponse { ResponseHeader = new(), Results = [result] });
        }));

        var error = await Assert.ThrowsAsync<UaException>(async () => await client.ExportNamespaceAsync(Root));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(calls, Is.EqualTo(1));
        await client.ExportNamespaceAsync(Root);
        Assert.That(calls, Is.EqualTo(2));
    }

    /// <summary>从服务器的地址空间生成浏览与读取响应，允许用例在交付前替换协议字段。</summary>
    private static UaNamespaceMetadataClient Client(UaServer server, Func<IUaServiceRequest, IUaServiceResponse, IUaServiceResponse>? transform = null)
        => new(new UaTypeDiscoveryTransport((request, _) =>
        {
            IUaServiceResponse response = request switch
            {
                BrowseRequest browse => new BrowseResponse
                {
                    ResponseHeader = new(),
                    Results = browse.NodesToBrowse!.Select(item => new BrowseResult
                    {
                        References = server.AddressSpace.Browse(item).ToArray()
                    }).ToArray()
                },
                ReadRequest read => new ReadResponse
                {
                    ResponseHeader = new(),
                    Results = read.NodesToRead!.Select(item =>
                    server.AddressSpace.TryGetNode(item.NodeId, out var node) ? node!.Read(item.AttributeId) : new UaDataValue(default, UaStatusCodes.BadNodeIdUnknown)).ToArray()
                },
                _ => throw new InvalidOperationException("Unexpected namespace client test request.")
            };
            return Task.FromResult(transform?.Invoke(request, response) ?? response);
        }));
    /// <summary>合法对象引用为预算测试提供真实输入，失败不能来自空NodeId或错误节点种类。</summary>
    private static ReferenceDescription Reference() => new()
    {
        NodeId = new(Root),
        NodeClass = NodeClass.Object,
        IsForward = true,
        ReferenceTypeId = UaNodeIds.HasComponent,
        BrowseName = new(0, "Metadata")
    };
}
