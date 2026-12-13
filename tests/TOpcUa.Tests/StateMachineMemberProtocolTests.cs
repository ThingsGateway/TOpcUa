using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>隐式类型成员通过真实TCP发现、Call、读写和原类型删除验证，不依赖同库内存调用结果。</summary>
public sealed class StateMachineMemberProtocolTests
{
    /// <summary>类型方法身份解析到实际组件签名，可选参数结果和两个实例值沿线上保持独立。</summary>
    [Test]
    public async Task TcpInheritedMethodsAndMemberValuesUseTheActualComponentInstance()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = new UaServer(); var model = new StateMachineMemberTestModel(server);
        var machine = model.Create(handler: context =>
        {
            var result = StateMachineMemberTestModel.Sum(context);
            result.InputArgumentResults = new uint[context.InputArguments.Span[1].Type == UaBuiltInType.Null ? 1 : 2];
            return result;
        });
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint(); await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token); await client.OpenSessionAsync(timeout.Token);
        var owner = await Resolve(client, machine.NodeId, timeout.Token, StateMachineMemberTestModel.First);
        var firstValue = await Resolve(client, machine.NodeId, timeout.Token, StateMachineMemberTestModel.First, StateMachineMemberTestModel.Values);
        var secondValue = await Resolve(client, machine.NodeId, timeout.Token, StateMachineMemberTestModel.Second, StateMachineMemberTestModel.Values);
        var called = await client.CallAsync(new CallRequest
        {
            MethodsToCall = new[] { new CallMethodRequest { ObjectId = owner,
            MethodId = StateMachineMemberTestModel.Id("Inspect"), InputArguments = new[] { UaVariant.FromUInt32(37) } } }
        }, timeout.Token);
        Assert.That(called.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(called.Results!.Single().StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(called.Results!.Single().InputArgumentResults, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Assert.That(called.Results!.Single().OutputArguments!.Single().GetUInt32(), Is.EqualTo(37));
        var write = await client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[] { new WriteValue { NodeId = firstValue,
            AttributeId = UaAttributeIds.Value, Value = new UaDataValue(new UaVariant(UaBuiltInType.UInt32, new uint[] { 31, 41 }, true)) } }
        }, timeout.Token);
        Assert.That(write.Results!.Single(), Is.EqualTo(UaStatusCodes.Good));
        var read = await Read(client, timeout.Token, firstValue, secondValue);
        Assert.That(read.Results!.Select(value => value.StatusCode), Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.Good }));
        Assert.That(read.Results![0].Value!.Value.Value, Is.EqualTo(new uint[] { 31, 41 }));
        Assert.That(read.Results[1].Value!.Value.Value, Is.EqualTo(new uint[] { 4, 9 }));
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(removedNodes: new[] { model.DerivedType }));
        var removed = await Read(client, timeout.Token, firstValue, secondValue);
        Assert.That(removed.Results!.Select(value => value.StatusCode), Is.EqualTo(new[] { UaStatusCodes.BadNodeIdUnknown, UaStatusCodes.BadNodeIdUnknown }));
        Assert.That(server.StateMachines.Count, Is.Zero);
    }

    /// <summary>客户端只按标准限定路径发现，必须返回一个完整本地目标。</summary>
    private static async Task<UaNodeId> Resolve(UaClient client, UaNodeId root, CancellationToken cancellationToken, params UaQualifiedName[] path)
    {
        var response = await client.TranslateBrowsePathsToNodeIdsAsync(new TranslateBrowsePathsToNodeIdsRequest
        {
            BrowsePaths = new[] {
            new BrowsePath { StartingNode = root, RelativePath = new() { Elements = path.Select(name => new RelativePathElement {
                TargetName = name, ReferenceTypeId = UaNodeIds.Aggregates, IncludeSubtypes = true }).ToArray() } } }
        }, cancellationToken);
        Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        var result = response.Results!.Single(); Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(result.Targets, Has.Length.EqualTo(1));
        Assert.That(result.Targets![0].RemainingPathIndex, Is.EqualTo(uint.MaxValue));
        Assert.That(result.Targets[0].TargetId.ServerIndex, Is.Zero);
        return result.Targets[0].TargetId.NodeId;
    }

    /// <summary>同一真实Read请求观察两个已安装实例或同批退休结果，不逐个调用内存字段。</summary>
    private static ValueTask<ReadResponse> Read(UaClient client, CancellationToken cancellationToken, params UaNodeId[] nodes)
        => client.ReadAsync(new ReadRequest { NodesToRead = nodes.Select(id => new ReadValueId { NodeId = id, AttributeId = UaAttributeIds.Value }).ToArray() }, cancellationToken);
}
