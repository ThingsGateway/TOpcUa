using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>角色客户端从完整声明图读取，拒绝错形状成功包络，并保持准确错误、取消及独占正文。</summary>
public sealed class RoleClientTests
{
    /// <summary>固定角色身份让失败后的读取和写入验证同一个对象。</summary>
    private static readonly UaNodeId Role = new("role-client", 1);

    /// <summary>六字段和只有必选字段的服务均能读取；可选缺失保持默认语义，返回值不共享服务端正文。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task CompleteAndMandatoryOnlyModelsReturnOwnedExactConfiguration(bool optional)
    {
        await using var server = new UaServer(); server.Roles.AddRole("Reader", nodeId: Role);
        server.Roles.Configure(Role, new()
        {
            Identities = new[] { RoleManagementTests.Rule("reader") },
            ApplicationsExclude = false,
            Applications = new[] { "urn:app" },
            EndpointsExclude = false,
            Endpoints = new[] { RoleManagementTests.Endpoint() },
            CustomConfiguration = true
        });
        var client = Client(server, (_, response) =>
        {
            if (!optional && response is TranslateBrowsePathsToNodeIdsResponse translated)
                for (var index = 1; index < translated.Results!.Length; index++) translated.Results[index] = new() { StatusCode = UaStatusCodes.BadNoMatch };
            return response;
        });
        var result = await client.ReadAsync(Role); Assert.That(result.Identities.Single().Criteria, Is.EqualTo("reader"));
        Assert.That(result.ApplicationsExclude, Is.EqualTo(!optional)); Assert.That(result.EndpointsExclude, Is.EqualTo(!optional));
        Assert.That(result.CustomConfiguration, Is.EqualTo(optional));
        Assert.That(result.Applications, Is.EqualTo(optional ? new[] { "urn:app" } : Array.Empty<string>()));
        if (optional) { Assert.That(result.Endpoints.Single().EndpointUrl, Is.EqualTo(RoleManagementTests.Endpoint().EndpointUrl)); result.Endpoints[0].EndpointUrl = "opc.tcp://modified:4840"; }
        result.Identities[0].Criteria = "modified";
        Assert.That((await client.ReadAsync(Role)).Identities.Single().Criteria, Is.EqualTo("reader"));
        Assert.That(server.Roles.TryGet(Role, out var actual), Is.True); Assert.That(actual!.Configuration.Endpoints.Single().EndpointUrl, Is.EqualTo(RoleManagementTests.Endpoint().EndpointUrl));
    }

    /// <summary>路径必须完整、唯一且本地；所有线类型、秩及结构正文均受校验，错误后同一客户端可恢复。</summary>
    [TestCase("path-header")]
    [TestCase("path-count")]
    [TestCase("path-null")]
    [TestCase("path-missing-required")]
    [TestCase("path-empty")]
    [TestCase("path-multiple")]
    [TestCase("path-incomplete")]
    [TestCase("path-remote")]
    [TestCase("path-uri")]
    [TestCase("path-duplicate")]
    [TestCase("read-header")]
    [TestCase("read-count")]
    [TestCase("read-empty-value")]
    [TestCase("read-scalar")]
    [TestCase("read-matrix")]
    [TestCase("read-storage")]
    [TestCase("read-wrong-structure")]
    [TestCase("read-invalid-rule")]
    [TestCase("read-flag-storage")]
    [TestCase("read-flag-type")]
    [TestCase("read-invalid-uri")]
    public async Task MalformedRoleReadIsRejectedAndTheNextReadRecovers(string fault)
    {
        await using var server = new UaServer(); server.Roles.AddRole("Reader", nodeId: Role); server.Roles.AddIdentity(Role, RoleManagementTests.Rule("reader"));
        var corrupt = true; var client = Client(server, (_, response) =>
        {
            if (!corrupt) return response;
            if (response is TranslateBrowsePathsToNodeIdsResponse paths)
            {
                var results = paths.Results!; var target = results[0].Targets![0];
                switch (fault)
                {
                    case "path-header": paths.ResponseHeader = null!; break;
                    case "path-count": paths.Results = results[..^1]; break;
                    case "path-null": results[0] = null!; break;
                    case "path-missing-required": results[0].StatusCode = UaStatusCodes.BadNoMatch; break;
                    case "path-empty": results[0].Targets = Array.Empty<BrowsePathTarget>(); break;
                    case "path-multiple": results[0].Targets = new[] { target, target }; break;
                    case "path-incomplete": target.RemainingPathIndex = 0; break;
                    case "path-remote": target.TargetId = target.TargetId with { ServerIndex = 1 }; break;
                    case "path-uri": target.TargetId = target.TargetId with { NamespaceUri = "urn:remote" }; break;
                    case "path-duplicate": results[1].Targets = new[] { target }; break;
                }
                return paths;
            }
            if (response is not ReadResponse read) return response;
            var values = read.Results!; var value = values[0].Value!.Value;
            switch (fault)
            {
                case "read-header": read.ResponseHeader = null!; break;
                case "read-count": read.Results = values[..^1]; break;
                case "read-empty-value": values[0] = default; break;
                case "read-scalar": values[0] = new(value with { IsArray = false }); break;
                case "read-matrix": values[0] = new(value with { Dimensions = new[] { 1 } }); break;
                case "read-storage": values[0] = new(value with { Value = new[] { "wrong" } }); break;
                case "read-wrong-structure": values[0] = new(value with { Value = new[] { UaMessageEncoding.EncodeExtension(new Argument()) } }); break;
                case "read-invalid-rule": values[0] = new(value with { Value = new[] { UaMessageEncoding.EncodeExtension(new IdentityMappingRuleType { CriteriaType = IdentityCriteriaType.UserName }) } }); break;
                case "read-flag-storage": values[1] = new(new(UaBuiltInType.Boolean, "false")); break;
                case "read-flag-type": values[1] = new(UaVariant.FromInt32(0)); break;
                case "read-invalid-uri": values[2] = new(new(UaBuiltInType.String, new[] { "relative" }, true)); break;
            }
            return read;
        });
        var error = await Assert.ThrowsAsync<UaException>(async () => await client.ReadAsync(Role));
        Assert.That(error!.StatusCode, Is.EqualTo(fault == "path-missing-required" ? UaStatusCodes.BadNoMatch : UaStatusCodes.BadDecodingError));
        corrupt = false; Assert.That((await client.ReadAsync(Role)).Identities.Single().Criteria, Is.EqualTo("reader"));
    }

    /// <summary>服务、方法和参数的拒绝保持真实状态，禁止自动重放变更以掩盖失败。</summary>
    [TestCase("service")]
    [TestCase("method")]
    [TestCase("argument")]
    public async Task MutationRejectionsPreserveExactStatusesAndAreNeverReplayed(string level)
    {
        var calls = 0; var status = UaStatusCodes.BadTimeout;
        var client = new UaRoleClient(new UaTypeDiscoveryTransport((_, _) =>
        {
            calls++; return Task.FromResult<IUaServiceResponse>(new CallResponse
            {
                ResponseHeader = new() { ServiceResult = level == "service" ? status : UaStatusCodes.Good },
                Results = new[] { new CallMethodResult { StatusCode = level == "method" ? status : UaStatusCodes.Good,
                    InputArgumentResults = new[] { level == "argument" ? status : UaStatusCodes.Good }, OutputArguments = Array.Empty<UaVariant>() } }
            });
        }));
        var error = await Assert.ThrowsAsync<UaException>(async () => await client.AddApplicationAsync(Role, "urn:app"));
        Assert.That(error!.StatusCode, Is.EqualTo(status)); Assert.That(calls, Is.EqualTo(1));
    }

    /// <summary>AddRole唯一返回值必须是有效标量NodeId，损坏包络、逐参数状态及输出形状都不能伪报成功。</summary>
    [TestCase("header")]
    [TestCase("missing")]
    [TestCase("extra")]
    [TestCase("null")]
    [TestCase("arguments")]
    [TestCase("diagnostics")]
    [TestCase("outputs")]
    [TestCase("type")]
    [TestCase("array")]
    [TestCase("matrix")]
    [TestCase("storage")]
    [TestCase("empty-id")]
    public async Task AddRoleMalformedSuccessCannotProduceAValidIdentifier(string fault)
    {
        var output = new UaVariant(fault == "type" ? UaBuiltInType.String : UaBuiltInType.NodeId,
            fault == "storage" ? "invalid" : fault == "empty-id" ? default(UaNodeId) : Role, fault == "array", fault == "matrix" ? new[] { 1 } : null);
        var result = new CallMethodResult
        {
            InputArgumentResults = fault == "arguments" ? new uint[1] : null,
            InputArgumentDiagnosticInfos = fault == "diagnostics" ? new[] { new UaDiagnosticInfo() } : null,
            OutputArguments = fault == "outputs" ? Array.Empty<UaVariant>() : new[] { output }
        };
        var client = new UaRoleClient(new UaTypeDiscoveryTransport((_, _) => Task.FromResult<IUaServiceResponse>(new CallResponse
        {
            ResponseHeader = fault == "header" ? null! : new(),
            Results = fault == "missing" ? null : fault == "extra" ? new[] { result, result }
                : fault == "null" ? new CallMethodResult[] { null! } : new[] { result }
        })));
        Assert.That((await Assert.ThrowsAsync<UaException>(async () => await client.AddRoleAsync("Reader", null)))!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
    }

    /// <summary>写开关先解析当前属性，逐项失败和坏结果数量不能被Good服务头覆盖，后继写仍可成功。</summary>
    [TestCase("header")]
    [TestCase("count")]
    [TestCase("status")]
    [TestCase("optional-missing")]
    public async Task BooleanWritesCheckCurrentTargetsAndExactResults(string fault)
    {
        await using var server = new UaServer(); server.Roles.AddRole("Reader", nodeId: Role); var corrupt = true;
        var client = Client(server, (_, response) =>
        {
            if (!corrupt) return response;
            if (fault == "optional-missing" && response is TranslateBrowsePathsToNodeIdsResponse paths) paths.Results![1] = new() { StatusCode = UaStatusCodes.BadNoMatch };
            if (response is WriteResponse write)
            {
                if (fault == "header") write.ResponseHeader = null!;
                if (fault == "count") write.Results = Array.Empty<uint>();
                if (fault == "status") write.Results = new[] { UaStatusCodes.BadNotWritable };
            }
            return response;
        });
        var expected = fault == "status" ? UaStatusCodes.BadNotWritable : fault == "optional-missing" ? UaStatusCodes.BadNotSupported : UaStatusCodes.BadDecodingError;
        Assert.That((await Assert.ThrowsAsync<UaException>(async () => await client.SetApplicationsExcludeAsync(Role, false)))!.StatusCode, Is.EqualTo(expected));
        corrupt = false; await client.SetApplicationsExcludeAsync(Role, true); Assert.That((await client.ReadAsync(Role)).ApplicationsExclude, Is.True);
    }

    /// <summary>发送前取消不产生请求，忽略令牌的路径、读取、方法和写响应也不能使迟到操作报告成功。</summary>
    [TestCase("before")]
    [TestCase("paths")]
    [TestCase("read")]
    [TestCase("call")]
    [TestCase("write")]
    public async Task CancellationRejectsEveryLateResponseAndTheNextOperationRecovers(string phase)
    {
        using var cancellation = new CancellationTokenSource(); await using var server = new UaServer(); server.Roles.AddRole("Reader", nodeId: Role);
        var calls = 0; var cancel = true;
        var client = Client(server, (request, response) =>
        {
            calls++; if (cancel && (phase == "paths" && request is TranslateBrowsePathsToNodeIdsRequest || phase == "read" && request is ReadRequest
                || phase == "call" && request is CallRequest || phase == "write" && request is WriteRequest)) cancellation.Cancel();
            return response;
        });
        if (phase == "before") cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
        {
            if (phase is "before" or "call") await client.AddApplicationAsync(Role, "urn:app", cancellation.Token);
            else if (phase == "write") await client.SetEndpointsExcludeAsync(Role, false, cancellation.Token);
            else await client.ReadAsync(Role, cancellation.Token);
        });
        Assert.That(calls, Is.EqualTo(phase == "before" ? 0 : phase is "read" or "write" ? 2 : 1));
        cancel = false; await client.AddApplicationAsync(Role, "urn:recovered"); Assert.That((await client.ReadAsync(Role)).Applications, Does.Contain("urn:recovered"));
    }

    /// <summary>通过服务器地址空间处理角色请求，再将响应交给用例变换以覆盖异常响应。</summary>
    private static UaRoleClient Client(UaServer server, Func<IUaServiceRequest, IUaServiceResponse, IUaServiceResponse> transform)
        => new(new UaTypeDiscoveryTransport(async (request, token) =>
        {
            var space = server.AddressSpace;
            IUaServiceResponse response = request switch
            {
                TranslateBrowsePathsToNodeIdsRequest paths => new TranslateBrowsePathsToNodeIdsResponse { ResponseHeader = new(), Results = paths.BrowsePaths!.Select(space.Translate).ToArray() },
                ReadRequest read => new ReadResponse
                {
                    ResponseHeader = new(),
                    Results = read.NodesToRead!.Select(item =>
                    space.TryGetNode(item.NodeId, out var node) ? node!.Read(item.AttributeId) : new UaDataValue(default, UaStatusCodes.BadNodeIdUnknown)).ToArray()
                },
                CallRequest call => new CallResponse { ResponseHeader = new(), Results = new[] { await space.CallAsync(call.MethodsToCall![0], token) } },
                WriteRequest write => new WriteResponse { ResponseHeader = new(), Results = write.NodesToWrite!.Select(item => space.WriteAttribute(item, DateTime.UtcNow, null)).ToArray() },
                _ => throw new InvalidOperationException("Unexpected role client test request.")
            };
            return transform(request, response);
        }));
}
