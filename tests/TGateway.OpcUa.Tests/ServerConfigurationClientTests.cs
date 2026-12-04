using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;
using TGateway.OpcUa.Verification;

namespace TGateway.OpcUa.Tests;

/// <summary>在完整服务响应边界注入坏包，客户端必须保留准确错误、响应取消且不重放管理操作。</summary>
public sealed class ServerConfigurationClientTests
{
    /// <summary>服务头、逐参数状态、平行证书及浏览路径错误各自具有独立可观察的拒绝断言。</summary>
    [TestCase("missing-header", UaStatusCodes.BadDecodingError)]
    [TestCase("service-error", UaStatusCodes.BadServerHalted)]
    [TestCase("method-error", UaStatusCodes.BadUserAccessDenied)]
    [TestCase("missing-result", UaStatusCodes.BadDecodingError)]
    [TestCase("null-result", UaStatusCodes.BadDecodingError)]
    [TestCase("input-count", UaStatusCodes.BadDecodingError)]
    [TestCase("input-error", UaStatusCodes.BadTypeMismatch)]
    [TestCase("diagnostic-count", UaStatusCodes.BadDecodingError)]
    [TestCase("output-count", UaStatusCodes.BadDecodingError)]
    [TestCase("output-type", UaStatusCodes.BadDecodingError)]
    [TestCase("output-matrix", UaStatusCodes.BadDecodingError)]
    [TestCase("parallel-length", UaStatusCodes.BadDecodingError)]
    [TestCase("empty-certificate", UaStatusCodes.BadDecodingError)]
    [TestCase("null-certificate-type", UaStatusCodes.BadDecodingError)]
    [TestCase("empty-csr", UaStatusCodes.BadDecodingError)]
    [TestCase("path-count", UaStatusCodes.BadDecodingError)]
    [TestCase("path-incomplete", UaStatusCodes.BadDecodingError)]
    [TestCase("path-remote", UaStatusCodes.BadDecodingError)]
    [TestCase("path-duplicate", UaStatusCodes.BadDecodingError)]
    [TestCase("read-error", UaStatusCodes.BadNotReadable)]
    [TestCase("read-shape", UaStatusCodes.BadDecodingError)]
    public async Task MalformedConfigurationResponseIsRejectedExactlyOnce(string fault, uint expected)
    {
        using var fixture = new SecurityHandshakeFixture(); await using var server = ServerConfigurationTests.Server(fixture); server.EnableServerConfiguration();
        await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint()); var calls = 0;
        var transport = ServerConfigurationTests.Local(server, response =>
        {
            if (response is CallResponse call)
            {
                calls++;
                var result = call.Results![0];
                switch (fault)
                {
                    case "missing-header": call.ResponseHeader = null!; break;
                    case "service-error": call.ResponseHeader.ServiceResult = UaStatusCodes.BadServerHalted; break;
                    case "method-error": result.StatusCode = UaStatusCodes.BadUserAccessDenied; break;
                    case "missing-result": call.Results = Array.Empty<CallMethodResult>(); break;
                    case "null-result": call.Results = new CallMethodResult[] { null! }; break;
                    case "input-count": result.InputArgumentResults = new[] { UaStatusCodes.Good, UaStatusCodes.Good }; break;
                    case "input-error": result.InputArgumentResults = new[] { UaStatusCodes.BadTypeMismatch }; break;
                    case "diagnostic-count": result.InputArgumentDiagnosticInfos = new[] { new UaDiagnosticInfo(), new UaDiagnosticInfo() }; break;
                    case "output-count": result.OutputArguments = Array.Empty<UaVariant>(); break;
                    case "output-type": result.OutputArguments![0] = UaVariant.FromBoolean(true); break;
                    case "output-matrix": result.OutputArguments![0] = new(UaBuiltInType.NodeId, new[] { UaServerConfigurationIds.RsaSha256ApplicationCertificateType }, true, new[] { 1 }); break;
                    case "parallel-length": result.OutputArguments![0] = new(UaBuiltInType.NodeId, Array.Empty<UaNodeId>(), true); break;
                    case "empty-certificate": result.OutputArguments![1] = new(UaBuiltInType.ByteString, new[] { Array.Empty<byte>() }, true); break;
                    case "null-certificate-type": result.OutputArguments![0] = new(UaBuiltInType.NodeId, new[] { default(UaNodeId) }, true); break;
                    case "empty-csr": result.OutputArguments![0] = new(UaBuiltInType.ByteString, Array.Empty<byte>()); break;
                }
            }
            if (response is TranslateBrowsePathsToNodeIdsResponse paths)
                switch (fault)
                {
                    case "path-count": paths.Results = Array.Empty<BrowsePathResult>(); break;
                    case "path-incomplete": paths.Results![0].Targets![0].RemainingPathIndex = 0; break;
                    case "path-remote": paths.Results![0].Targets![0].TargetId = new(UaNodeIds.Server, ServerIndex: 1); break;
                    case "path-duplicate": paths.Results![1].Targets = paths.Results[0].Targets; break;
                }
            if (response is ReadResponse read)
            {
                if (fault == "read-error") read.Results![0] = new(default, UaStatusCodes.BadNotReadable);
                else if (fault == "read-shape") read.Results![0] = new(UaVariant.FromBoolean(true));
            }
            return response;
        });
        var remote = new UaServerConfigurationClient(transport);
        var error = await Assert.ThrowsAsync<UaException>(async () =>
        {
            if (fault.StartsWith("path-", StringComparison.Ordinal) || fault.StartsWith("read-", StringComparison.Ordinal)) await remote.ReadCapabilitiesAsync();
            else if (fault == "empty-csr") await remote.CreateSigningRequestAsync(default, UaServerConfigurationIds.RsaSha256ApplicationCertificateType, null, false, null);
            else await remote.GetCertificatesAsync(default);
        });
        Assert.That(error!.StatusCode, Is.EqualTo(expected));
        Assert.That(calls, Is.EqualTo(fault.StartsWith("path-", StringComparison.Ordinal) || fault.StartsWith("read-", StringComparison.Ordinal) ? 0 : 1));
        Assert.That((await new UaServerConfigurationClient(ServerConfigurationTests.Local(server)).GetCertificatesAsync(default)).Certificates.Single(), Is.EqualTo(fixture.ServerCertificate.RawData));
    }

    /// <summary>响应到达后取消仍必须传播，已执行请求不能被客户端重放或当作成功交付。</summary>
    [Test]
    public async Task CancellationAfterRemoteCompletionDoesNotReplayTheConfigurationCall()
    {
        using var fixture = new SecurityHandshakeFixture(); await using var server = ServerConfigurationTests.Server(fixture); server.EnableServerConfiguration();
        await server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint()); using var cancelled = new CancellationTokenSource(); var count = 0;
        var remote = new UaServerConfigurationClient(ServerConfigurationTests.Local(server, response => { count++; cancelled.Cancel(); return response; }));
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await remote.GetCertificatesAsync(default, cancelled.Token));
        Assert.That(count, Is.EqualTo(1));
        Assert.That((await new UaServerConfigurationClient(ServerConfigurationTests.Local(server)).GetCertificatesAsync(default)).Certificates.Single(), Is.EqualTo(fixture.ServerCertificate.RawData));
    }

    /// <summary>可选标准属性缺失时仍返回已知能力；必选属性缺失和存在但错误的枚举正文必须准确拒绝。</summary>
    [TestCase("optional-absent")]
    [TestCase("mandatory-absent")]
    [TestCase("invalid-application-type")]
    public async Task OptionalIdentityPropertiesDoNotBecomeMandatoryClientRequirements(string fault)
    {
        using var fixture = new SecurityHandshakeFixture(); await using var server = ServerConfigurationTests.Server(fixture); server.EnableServerConfiguration();
        var remote = new UaServerConfigurationClient(ServerConfigurationTests.Local(server, response =>
        {
            if (response is TranslateBrowsePathsToNodeIdsResponse translated)
            {
                if (fault == "optional-absent")
                    for (var index = 4; index < translated.Results!.Length; index++) translated.Results[index] = new() { StatusCode = UaStatusCodes.BadNoMatch };
                else if (fault == "mandatory-absent") translated.Results![0] = new() { StatusCode = UaStatusCodes.BadNoMatch };
            }
            if (fault == "invalid-application-type" && response is ReadResponse read) read.Results![6] = new(new UaVariant(UaBuiltInType.Int32, int.MaxValue));
            return response;
        }));
        if (fault == "optional-absent")
        {
            var capabilities = await remote.ReadCapabilitiesAsync();
            Assert.That(capabilities.ServerCapabilities, Is.EqualTo(new[] { "DA" })); Assert.That(capabilities.SupportedPrivateKeyFormats, Is.EqualTo(new[] { "PEM", "PFX" }));
            Assert.That(capabilities.ApplicationUri, Is.Null); Assert.That(capabilities.ApplicationType, Is.Null); Assert.That(capabilities.HasSecureElement, Is.Null);
        }
        else
        {
            var error = await Assert.ThrowsAsync<UaException>(async () => await remote.ReadCapabilitiesAsync());
            Assert.That(error!.StatusCode, Is.EqualTo(fault == "mandatory-absent" ? UaStatusCodes.BadNoMatch : UaStatusCodes.BadDecodingError));
        }
    }
}
