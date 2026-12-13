using System;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>通过完整服务响应边界注入坏包，证明配置文件客户端不会把残缺结果当作已成功更新。</summary>
public sealed class ConfigurationFileClientTests
{
    /// <summary>方法和服务的结构、参数数量、目标状态及版本各自都参与成功判定。</summary>
    [TestCase("path-header")]
    [TestCase("path-target-count")]
    [TestCase("external-target")]
    [TestCase("partial-path")]
    [TestCase("call-header")]
    [TestCase("call-result-count")]
    [TestCase("argument-status-count")]
    [TestCase("output-count")]
    [TestCase("target-count")]
    [TestCase("target-scalar")]
    [TestCase("version-type")]
    [TestCase("unchanged-version")]
    [TestCase("id-type")]
    [TestCase("uncertain-with-good-targets")]
    [TestCase("good-with-bad-targets")]
    public async Task MalformedUpdateResponsesAreRejectedBeforeReturningSuccess(string fault)
    {
        var transport = new UaTypeDiscoveryTransport((request, _) =>
        {
            IUaServiceResponse response;
            if (request is TranslateBrowsePathsToNodeIdsRequest)
            {
                var target = new BrowsePathTarget { RemainingPathIndex = uint.MaxValue, TargetId = new(UaConfigurationFileIds.InstanceCloseAndUpdate) };
                if (fault == "external-target") target.TargetId = new(UaConfigurationFileIds.InstanceCloseAndUpdate, "urn:remote");
                if (fault == "partial-path") target.RemainingPathIndex = 0;
                response = new TranslateBrowsePathsToNodeIdsResponse
                {
                    ResponseHeader = fault == "path-header" ? null! : new(),
                    Results = new[] {
                    new BrowsePathResult { Targets = fault == "path-target-count" ? Array.Empty<BrowsePathTarget>() : new[] { target } } }
                };
            }
            else
            {
                var result = new CallMethodResult
                {
                    OutputArguments = new[] { new UaVariant(UaBuiltInType.StatusCode, new[] { UaStatusCodes.Good }, true),
                    UaVariant.FromUInt32(ConfigurationFileProvider.UpdatedVersion), new(UaBuiltInType.Guid, Guid.Empty) }
                };
                switch (fault)
                {
                    case "argument-status-count": result.InputArgumentResults = new[] { UaStatusCodes.Good }; break;
                    case "output-count": result.OutputArguments = Array.Empty<UaVariant>(); break;
                    case "target-count": result.OutputArguments[0] = new(UaBuiltInType.StatusCode, Array.Empty<uint>(), true); break;
                    case "target-scalar": result.OutputArguments[0] = UaVariant.FromStatusCode(UaStatusCodes.Good); break;
                    case "version-type": result.OutputArguments[1] = new(UaBuiltInType.Int32, (int)ConfigurationFileProvider.UpdatedVersion); break;
                    case "unchanged-version": result.OutputArguments[1] = UaVariant.FromUInt32(ConfigurationFileProvider.InitialVersion); break;
                    case "id-type": result.OutputArguments[2] = new(UaBuiltInType.String, Guid.Empty.ToString()); break;
                    case "uncertain-with-good-targets": result.StatusCode = UaStatusCodes.Uncertain; result.OutputArguments[1] = UaVariant.FromUInt32(0); break;
                    case "good-with-bad-targets": result.OutputArguments[0] = new(UaBuiltInType.StatusCode, new[] { UaStatusCodes.BadNotSupported }, true); break;
                }
                response = new CallResponse { ResponseHeader = fault == "call-header" ? null! : new(), Results = fault == "call-result-count" ? Array.Empty<CallMethodResult>() : new[] { result } };
            }
            return Task.FromResult(response);
        });
        var error = await Assert.ThrowsAsync<UaException>(async () => await new UaConfigurationFileClient(transport).CloseAndUpdateAsync(1,
            ConfigurationFileProvider.InitialVersion, ConfigurationFileFixture.Targets()));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
    }

    /// <summary>无效本地目标及空确认身份在发出任何请求前拒绝，不能上传后才发现明显的调用错误。</summary>
    [TestCase("confirmation")]
    [TestCase("empty-targets")]
    [TestCase("null-target")]
    [TestCase("empty-path")]
    [TestCase("unknown-operation")]
    [TestCase("path-over-limit")]
    public async Task InvalidLocalUpdateArgumentsDoNotSendAnyServices(string fault)
    {
        var sent = 0; var transport = new UaTypeDiscoveryTransport((_, _) => { sent++; throw new InvalidOperationException("No service should be sent."); });
        var remote = new UaConfigurationFileClient(transport);
        if (fault == "confirmation") await Assert.ThrowsAsync<ArgumentException>(async () => await remote.ConfirmUpdateAsync(Guid.Empty));
        else
        {
            var targets = ConfigurationFileFixture.Targets();
            switch (fault)
            {
                case "empty-targets": targets = Array.Empty<ConfigurationUpdateTargetType>(); break;
                case "null-target": targets[0] = null!; break;
                case "empty-path": targets[0].Path = string.Empty; break;
                case "unknown-operation": targets[0].UpdateType = (ConfigurationUpdateType)int.MaxValue; break;
                case "path-over-limit": targets[0].Path = new string('x', 65537); break;
                default: throw new InvalidOperationException("Unknown local argument test.");
            }
            await Assert.CatchAsync<ArgumentException>(async () => await remote.WriteAsync(new byte[] { 1 }, ConfigurationFileProvider.InitialVersion, targets));
        }
        Assert.That(sent, Is.Zero);
    }

    /// <summary>版本读取独立核对属性路径、服务及逐项状态和UInt32标量形状，坏响应不能转成默认版本。</summary>
    [TestCase("valid", UaStatusCodes.Good)]
    [TestCase("read-header", UaStatusCodes.BadDecodingError)]
    [TestCase("read-results", UaStatusCodes.BadDecodingError)]
    [TestCase("read-service", UaStatusCodes.BadUserAccessDenied)]
    [TestCase("read-status", UaStatusCodes.BadNotReadable)]
    [TestCase("read-uncertain", UaStatusCodes.Uncertain)]
    [TestCase("missing-value", UaStatusCodes.BadDecodingError)]
    [TestCase("version-type", UaStatusCodes.BadDecodingError)]
    [TestCase("version-array", UaStatusCodes.BadDecodingError)]
    [TestCase("version-dimensions", UaStatusCodes.BadDecodingError)]
    public async Task VersionPropertyRequiresAnExactGoodUInt32Scalar(string fault, uint expected)
    {
        var readCalls = 0;
        var transport = new UaTypeDiscoveryTransport((request, _) =>
        {
            IUaServiceResponse response;
            if (request is TranslateBrowsePathsToNodeIdsRequest path)
            {
                Assert.That(path.BrowsePaths![0].StartingNode, Is.EqualTo(UaConfigurationFileIds.Instance));
                Assert.That(path.BrowsePaths[0].RelativePath!.Elements![0].ReferenceTypeId, Is.EqualTo(UaNodeIds.HasProperty));
                Assert.That(path.BrowsePaths[0].RelativePath!.Elements![0].TargetName, Is.EqualTo(new UaQualifiedName(0, "CurrentVersion")));
                response = new TranslateBrowsePathsToNodeIdsResponse
                {
                    ResponseHeader = new(),
                    Results = new[] { new BrowsePathResult { Targets = new[] {
                    new BrowsePathTarget { RemainingPathIndex = uint.MaxValue, TargetId = new(UaConfigurationFileIds.InstanceCurrentVersion) } } } }
                };
            }
            else if (request is ReadRequest read)
            {
                readCalls++; Assert.That(read.NodesToRead![0].NodeId, Is.EqualTo(UaConfigurationFileIds.InstanceCurrentVersion));
                Assert.That(read.NodesToRead[0].AttributeId, Is.EqualTo(UaAttributeIds.Value));
                UaVariant? value = UaVariant.FromUInt32(ConfigurationFileProvider.InitialVersion);
                if (fault == "missing-value") value = null;
                if (fault == "version-type") value = UaVariant.FromInt32((int)ConfigurationFileProvider.InitialVersion);
                if (fault == "version-array") value = new(UaBuiltInType.UInt32, new[] { ConfigurationFileProvider.InitialVersion }, true);
                if (fault == "version-dimensions") value = new(UaBuiltInType.UInt32, ConfigurationFileProvider.InitialVersion, Dimensions: new[] { 1 });
                response = new ReadResponse
                {
                    ResponseHeader = fault == "read-header" ? null! : new() { ServiceResult = fault == "read-service" ? UaStatusCodes.BadUserAccessDenied : UaStatusCodes.Good },
                    Results = fault == "read-results" ? Array.Empty<UaDataValue>() : new[] { new UaDataValue(value,
                        fault == "read-status" ? UaStatusCodes.BadNotReadable : fault == "read-uncertain" ? UaStatusCodes.Uncertain : UaStatusCodes.Good) }
                };
            }
            else throw new InvalidOperationException("The version test received an unexpected service.");
            return Task.FromResult(response);
        });
        if (expected == UaStatusCodes.Good) Assert.That(await new UaConfigurationFileClient(transport).ReadVersionAsync(), Is.EqualTo(ConfigurationFileProvider.InitialVersion));
        else
        {
            var error = await Assert.ThrowsAsync<UaException>(async () => await new UaConfigurationFileClient(transport).ReadVersionAsync());
            Assert.That(error!.StatusCode, Is.EqualTo(expected));
        }
        Assert.That(readCalls, Is.EqualTo(1));
    }
}
