using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>标准用户客户端拒绝坏响应、准确传播逐项错误与取消，不因响应失败重放已提交管理操作。</summary>
public sealed class UserManagementClientTests
{
    /// <summary>完整和缺少可选说明两种服务都返回准确策略，读取公开策略不会隐含读取受限Users。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task OptionalRestrictionsAndPublicPolicyReadKeepTheirExactShapes(bool optional)
    {
        await using var server = new UaServer(); var users = server.EnableUserManagement(UserManagementTests.Options()); users.AddUser("operator", UserManagementTests.InitialPassword);
        var lastCount = 0; var client = Client(server, (request, response) =>
        {
            if (request is TranslateBrowsePathsToNodeIdsRequest paths && response is TranslateBrowsePathsToNodeIdsResponse translated)
            {
                lastCount = paths.BrowsePaths!.Length;
                if (!optional) translated.Results![^1] = new() { StatusCode = UaStatusCodes.BadNoMatch };
            }
            return response;
        });
        var configuration = await client.ReadAsync(); Assert.That(configuration.Users.Single().UserName, Is.EqualTo("operator"));
        Assert.That(configuration.PasswordPolicy.MinimumLength, Is.EqualTo(8)); Assert.That(configuration.PasswordPolicy.MaximumLength, Is.EqualTo(256));
        Assert.That(configuration.PasswordPolicy.Options, Is.EqualTo(UserManagementTests.Options().PasswordOptions)); Assert.That(lastCount, Is.EqualTo(4));
        configuration.Users[0].Description = "mutated"; Assert.That((await client.ReadAsync()).Users.Single().Description, Is.Null);
        var policy = await client.ReadPasswordPolicyAsync(); Assert.That(lastCount, Is.EqualTo(3)); Assert.That(policy.MinimumLength, Is.EqualTo(8));
    }

    /// <summary>必选路径、唯一完整本地目标、准确线类型和结构正文全部受检查；同一客户端修复后可恢复。</summary>
    [TestCase("path-header")]
    [TestCase("path-count")]
    [TestCase("path-null")]
    [TestCase("path-missing")]
    [TestCase("path-remote")]
    [TestCase("path-uri")]
    [TestCase("path-partial")]
    [TestCase("path-duplicate")]
    [TestCase("path-multiple")]
    [TestCase("read-header")]
    [TestCase("read-count")]
    [TestCase("read-empty")]
    [TestCase("users-scalar")]
    [TestCase("users-matrix")]
    [TestCase("users-type")]
    [TestCase("users-duplicate")]
    [TestCase("users-name")]
    [TestCase("range-type")]
    [TestCase("range-invalid")]
    [TestCase("options-type")]
    [TestCase("restrictions-null")]
    public async Task MalformedReadsAreRejectedAndTheFollowingReadRecovers(string fault)
    {
        await using var server = new UaServer(); server.EnableUserManagement(UserManagementTests.Options()).AddUser("operator", UserManagementTests.InitialPassword);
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
                    case "path-missing": results[0].StatusCode = UaStatusCodes.BadNoMatch; break;
                    case "path-remote": target.TargetId = target.TargetId with { ServerIndex = 1 }; break;
                    case "path-uri": target.TargetId = target.TargetId with { NamespaceUri = "urn:remote" }; break;
                    case "path-partial": target.RemainingPathIndex = 0; break;
                    case "path-duplicate": results[1].Targets = new[] { target }; break;
                    case "path-multiple": results[0].Targets = new[] { target, target }; break;
                }
            }
            if (response is not ReadResponse read) return response; var values = read.Results!; var users = values[0].Value!.Value;
            switch (fault)
            {
                case "read-header": read.ResponseHeader = null!; break;
                case "read-count": read.Results = values[..^1]; break;
                case "read-empty": values[0] = default; break;
                case "users-scalar": values[0] = new(users with { IsArray = false }); break;
                case "users-matrix": values[0] = new(users with { Dimensions = new[] { 1 } }); break;
                case "users-type": values[0] = new(users with { Value = new[] { UaMessageEncoding.EncodeExtension(new Argument()) } }); break;
                case "users-duplicate": values[0] = new(users with { Value = new[] { ((UaExtensionObject[])users.Value!)[0], ((UaExtensionObject[])users.Value!)[0] } }); break;
                case "users-name": values[0] = new(users with { Value = new[] { UaMessageEncoding.EncodeExtension(new UserManagementDataType()) } }); break;
                case "range-type": values[1] = new(new(UaBuiltInType.ExtensionObject, UaMessageEncoding.EncodeExtension(new Argument()))); break;
                case "range-invalid": values[1] = new(new(UaBuiltInType.ExtensionObject, UaMessageEncoding.EncodeExtension(new Protocol.Range { Low = double.NaN, High = 8 }))); break;
                case "options-type": values[2] = new(UaVariant.FromInt32(0)); break;
                case "restrictions-null": values[3] = new(default(UaVariant)); break;
            }
            return read;
        });
        var error = await Assert.ThrowsAsync<UaException>(async () => await client.ReadAsync());
        Assert.That(error!.StatusCode, Is.EqualTo(fault == "path-missing" ? UaStatusCodes.BadNoMatch : UaStatusCodes.BadDecodingError));
        corrupt = false; Assert.That((await client.ReadAsync()).Users.Single().UserName, Is.EqualTo("operator"));
    }

    /// <summary>成功包络中的坏方法/参数和额外正文都不能伪报成功；已发送操作只调用一次，后继仍可正常执行。</summary>
    [TestCase("header")]
    [TestCase("service")]
    [TestCase("count")]
    [TestCase("null")]
    [TestCase("method")]
    [TestCase("arguments")]
    [TestCase("argument-status")]
    [TestCase("diagnostics")]
    [TestCase("output")]
    public async Task MalformedMethodResponsesAreRejectedWithoutReplayingTheCommittedOperation(string fault)
    {
        await using var server = new UaServer(); var users = server.EnableUserManagement(UserManagementTests.Options()); var calls = 0; var corrupt = true;
        var client = Client(server, (request, response) =>
        {
            if (request is not CallRequest || response is not CallResponse call) return response; calls++; if (!corrupt) return call; var result = call.Results![0];
            switch (fault)
            {
                case "header": call.ResponseHeader = null!; break;
                case "service": call.ResponseHeader.ServiceResult = UaStatusCodes.BadUserAccessDenied; break;
                case "count": call.Results = Array.Empty<CallMethodResult>(); break;
                case "null": call.Results[0] = null!; break;
                case "method": result.StatusCode = UaStatusCodes.BadNotSupported; break;
                case "arguments": result.InputArgumentResults = new[] { UaStatusCodes.Good }; break;
                case "argument-status": result.InputArgumentResults = new[] { UaStatusCodes.Good, UaStatusCodes.BadOutOfRange, UaStatusCodes.Good, UaStatusCodes.Good }; break;
                case "diagnostics": result.InputArgumentDiagnosticInfos = new[] { new UaDiagnosticInfo() }; break;
                case "output": result.OutputArguments = new[] { UaVariant.FromBoolean(true) }; break;
            }
            return call;
        });
        var error = await Assert.ThrowsAsync<UaException>(async () => await client.AddUserAsync("committed", UserManagementTests.InitialPassword, default, null));
        var expected = fault == "service" ? UaStatusCodes.BadUserAccessDenied : fault == "method" ? UaStatusCodes.BadNotSupported
            : fault == "argument-status" ? UaStatusCodes.BadOutOfRange : UaStatusCodes.BadDecodingError;
        Assert.That(error!.StatusCode, Is.EqualTo(expected)); Assert.That(calls, Is.EqualTo(1)); Assert.That(users.GetUsers().Single().UserName, Is.EqualTo("committed"));
        corrupt = false; await client.ModifyUserAsync("committed", true, UserManagementTests.NextPassword, false, default, true, "recovered");
        Assert.That(calls, Is.EqualTo(2)); Assert.That(UserManagementTests.Proof(users, "committed", UserManagementTests.NextPassword).Check(), Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>发送前取消不触发请求，迟到路径/读/方法响应也不返回成功；客户端不隐式重放更改。</summary>
    [TestCase("before")]
    [TestCase("path")]
    [TestCase("read")]
    [TestCase("call")]
    public async Task CancellationIsCheckedBeforeSendingAndAfterEveryAwaitedResponse(string phase)
    {
        await using var server = new UaServer(); var users = server.EnableUserManagement(UserManagementTests.Options()); using var cancellation = new CancellationTokenSource();
        var calls = 0; var cancel = true; var client = Client(server, (request, response) =>
        {
            calls++;
            if (cancel && (phase == "path" && request is TranslateBrowsePathsToNodeIdsRequest || phase == "read" && request is ReadRequest || phase == "call" && request is CallRequest)) cancellation.Cancel();
            return response;
        });
        if (phase == "before") cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
        {
            if (phase is "before" or "call") await client.AddUserAsync("committed", UserManagementTests.InitialPassword, default, null, cancellation.Token);
            else await client.ReadAsync(cancellation.Token);
        });
        Assert.That(calls, Is.EqualTo(phase == "before" ? 0 : phase == "read" ? 2 : 1));
        Assert.That(users.GetUsers().Select(item => item.UserName), Is.EqualTo(phase == "call" ? new[] { "committed" } : Array.Empty<string>()));
        cancel = false; await client.AddUserAsync("successor", UserManagementTests.InitialPassword, default, null);
        Assert.That((await client.ReadAsync()).Users.Select(item => item.UserName), Is.EqualTo(phase == "call" ? new[] { "committed", "successor" } : new[] { "successor" }));
    }

    /// <summary>替身执行真实服务语义后才改变响应，只用于协议边界注入，不读写私有运行时状态。</summary>
    private static UaUserManagementClient Client(UaServer server, Func<IUaServiceRequest, IUaServiceResponse, IUaServiceResponse> transform)
        => new(new UaTypeDiscoveryTransport(async (request, token) =>
        {
            var space = server.AddressSpace;
            IUaServiceResponse response = request switch
            {
                TranslateBrowsePathsToNodeIdsRequest paths => new TranslateBrowsePathsToNodeIdsResponse { ResponseHeader = new(), Results = paths.BrowsePaths!.Select(space.Translate).ToArray() },
                ReadRequest read => new ReadResponse
                {
                    ResponseHeader = new(),
                    Results = read.NodesToRead!.Select(item => space.TryGetNode(item.NodeId, out var node)
                    ? node!.Read(item.AttributeId) : new UaDataValue(default, UaStatusCodes.BadNodeIdUnknown)).ToArray()
                },
                CallRequest call => new CallResponse { ResponseHeader = new(), Results = new[] { await space.CallAsync(call.MethodsToCall![0], token) } },
                _ => throw new InvalidOperationException("Unexpected user management client request.")
            };
            return transform(request, response);
        }));
}
