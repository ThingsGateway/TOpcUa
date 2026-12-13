using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>
/// 验证运行时模型发现的并发、失效和依赖闭包，不以结构自往返代替发现行为。
/// </summary>
public sealed class ComplexTypeLoaderTests
{
    /// <summary>
    /// 两个等待者合并一次发现；取消其中一个不会破坏另一个的完整结果。
    /// </summary>
    [Test]
    public async Task ConcurrentDiscoverySharesWorkAndCancellationOnlyStopsOneWaiter()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var cancelled = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var namespacesRead = 0;
        var definitionsRead = 0;
        var id = new UaNodeId(100, 1);
        var transport = new UaTypeDiscoveryTransport(async (request, token) =>
        {
            if (request is BrowseRequest) return new BrowseResponse { ResponseHeader = new(), Results = new[] { new BrowseResult() } };
            var read = (ReadRequest)request;
            if (read.NodesToRead![0].NodeId == UaNodeIds.NamespaceArray)
            {
                Interlocked.Increment(ref namespacesRead);
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
                return Namespaces("urn:types");
            }
            Interlocked.Increment(ref definitionsRead);
            return Definition("Sample", new StructureDefinition
            {
                DefaultEncodingId = new UaNodeId(101, 1),
                Fields = Array.Empty<StructureField>()
            });
        });
        using var loader = new UaComplexTypeLoader(transport);
        var first = loader.LoadAsync(id, cancelled.Token).AsTask();
        await entered.Task.WaitAsync(timeout.Token);
        var second = loader.LoadAsync(id, timeout.Token).AsTask();
        cancelled.Cancel();
        await Assert.ThrowsAsync<TaskCanceledException>(async () => await first);
        release.TrySetResult();
        var descriptor = await second;
        Assert.That(descriptor.Name, Is.EqualTo("Sample"));
        Assert.That(descriptor.NamespaceUri, Is.EqualTo("urn:types"));
        Assert.That(namespacesRead, Is.EqualTo(1));
        Assert.That(definitionsRead, Is.EqualTo(1));
        Assert.That(await loader.LoadAsync(id, timeout.Token), Is.SameAs(descriptor));
        Assert.That(definitionsRead, Is.EqualTo(1));
    }

    /// <summary>
    /// 模型失效发生在命名空间读取中时，旧响应不得进入新代次缓存。
    /// </summary>
    [Test]
    public async Task InvalidationRejectsOldNamespaceReplyAndAllowsReload()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        var transport = new UaTypeDiscoveryTransport(async (request, token) =>
        {
            if (request is BrowseRequest) return new BrowseResponse { ResponseHeader = new(), Results = new[] { new BrowseResult() } };
            var read = (ReadRequest)request;
            if (read.NodesToRead![0].NodeId == UaNodeIds.NamespaceArray)
            {
                if (Interlocked.Increment(ref reads) == 1)
                {
                    entered.TrySetResult();
                    await release.Task.WaitAsync(token);
                    return Namespaces("urn:old");
                }
                return Namespaces("urn:current");
            }
            return Definition("Current", new StructureDefinition
            {
                DefaultEncodingId = new UaNodeId(101, 1),
                Fields = Array.Empty<StructureField>()
            });
        });
        using var loader = new UaComplexTypeLoader(transport);
        var old = loader.LoadAsync(new UaNodeId(100, 1), timeout.Token).AsTask();
        await entered.Task.WaitAsync(timeout.Token);
        loader.Invalidate();
        var current = loader.LoadAsync(new UaNodeId(100, 1), timeout.Token).AsTask();
        release.TrySetResult();
        var error = await Assert.ThrowsAsync<UaException>(async () => await old);
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadSessionIdInvalid));
        var descriptor = await current;
        Assert.That(descriptor.NamespaceUri, Is.EqualTo("urn:current"));
        Assert.That(reads, Is.EqualTo(2));
        Assert.That(loader.Registry.TryGet(descriptor.DataTypeId, out var cached), Is.True);
        Assert.That(cached, Is.SameAs(descriptor));
    }

    /// <summary>
    /// 失败任务不缓存，纠正远端定义后相同类型能够重新发现。
    /// </summary>
    [Test]
    public async Task FailedDiscoveryCanRetryWithoutPublishingPartialTypes()
    {
        var attempts = 0;
        var transport = new UaTypeDiscoveryTransport((request, _) =>
        {
            if (request is BrowseRequest) return Task.FromResult<IUaServiceResponse>(new BrowseResponse { ResponseHeader = new(), Results = new[] { new BrowseResult() } });
            var read = (ReadRequest)request;
            if (read.NodesToRead![0].NodeId == UaNodeIds.NamespaceArray)
                return Task.FromResult<IUaServiceResponse>(Namespaces("urn:types"));
            if (++attempts == 1)
                return Task.FromResult<IUaServiceResponse>(new ReadResponse
                {
                    ResponseHeader = new(),
                    Results = new[] { new UaDataValue(null, UaStatusCodes.BadNodeIdUnknown), new UaDataValue(new UaVariant(UaBuiltInType.QualifiedName, new UaQualifiedName(1, "Sample"))),
                        new UaDataValue(null, UaStatusCodes.BadNodeIdUnknown) }
                });
            return Task.FromResult<IUaServiceResponse>(Definition("Sample", new StructureDefinition
            {
                DefaultEncodingId = new UaNodeId(101, 1),
                Fields = Array.Empty<StructureField>()
            }));
        });
        using var loader = new UaComplexTypeLoader(transport);
        var id = new UaNodeId(100, 1);
        var error = await Assert.ThrowsAsync<UaException>(async () => await loader.LoadAsync(id));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        Assert.That(loader.Registry.TryGet(id, out _), Is.False);
        Assert.That((await loader.LoadAsync(id)).BinaryEncodingId, Is.EqualTo(new UaNodeId(101, 1)));
        Assert.That(attempts, Is.EqualTo(2));
    }

    /// <summary>
    /// 递归字段、跨命名空间枚举和标量派生类型同时形成可执行的完整计划。
    /// </summary>
    [Test]
    public async Task RecursiveGraphPreservesEnumAndScalarAliasWireValues()
    {
        var root = new UaNodeId(100, 1);
        var mode = new UaNodeId(200, 2);
        var counter = new UaNodeId(201, 2);
        var responses = new Dictionary<UaNodeId, ReadResponse>
        {
            [root] = Definition("Root", new StructureDefinition
            {
                DefaultEncodingId = new UaNodeId(101, 1),
                StructureType = StructureType.StructureWithOptionalFields,
                Fields = new[]
                {
                    new StructureField { Name = "Mode", DataType = mode, ValueRank = UaValueRanks.Scalar },
                    new StructureField { Name = "Counter", DataType = counter, ValueRank = UaValueRanks.Scalar },
                    new StructureField { Name = "Next", DataType = root, ValueRank = UaValueRanks.Scalar, IsOptional = true }
                }
            }),
            [mode] = Definition("Mode", new EnumDefinition
            {
                Fields = new[] { new EnumField { Name = "Known", Value = 1 } }
            }),
            [counter] = new ReadResponse
            {
                ResponseHeader = new(),
                Results = new[] { new UaDataValue(null, UaStatusCodes.BadAttributeIdInvalid),
                    new UaDataValue(new UaVariant(UaBuiltInType.QualifiedName, new UaQualifiedName(2, "Counter"))),
                    new UaDataValue(new UaVariant(UaBuiltInType.Boolean, false)) }
            }
        };
        var transport = new UaTypeDiscoveryTransport((request, _) => Task.FromResult<IUaServiceResponse>(request switch
        {
            ReadRequest read when read.NodesToRead![0].NodeId == UaNodeIds.NamespaceArray => Namespaces("urn:root", "urn:dependency"),
            ReadRequest read => responses[read.NodesToRead![0].NodeId],
            BrowseRequest browse => new BrowseResponse
            {
                ResponseHeader = new(),
                Results = new[] { new BrowseResult { References = new[] { new ReferenceDescription
                {
                    NodeId = new UaExpandedNodeId(browse.NodesToBrowse![0].NodeId == mode ? UaNodeIds.Enumeration : UaNodeIds.UInt64)
                } } } }
            },
            _ => throw new InvalidOperationException("Unexpected discovery operation.")
        }));
        using var loader = new UaComplexTypeLoader(transport);
        var descriptor = await loader.LoadAsync(root);
        Assert.That(loader.Registry.TryGet(counter, out var alias), Is.True);
        Assert.That(alias!.EnumStorage, Is.EqualTo(UaBuiltInType.UInt64));
        Assert.That(loader.Registry.TryGet(mode, out var enumeration), Is.True);
        Assert.That(enumeration!.EnumMembers[0].Value, Is.EqualTo(1));
        Assert.That(enumeration.NamespaceUri, Is.EqualTo("urn:dependency"));
        var value = new UaStructureValue(descriptor) { ["Mode"] = -2, ["Counter"] = ulong.MaxValue };
        Assert.That(Convert.ToHexString(loader.Registry.Encode(value).Body!), Is.EqualTo("00000000FEFFFFFFFFFFFFFFFFFFFFFF"));
        Assert.That(loader.Registry.Decode(loader.Registry.Encode(value))!["Counter"], Is.EqualTo(ulong.MaxValue));
    }

    /// <summary>
    /// 释放装载器会取消共享服务，调用方持有的传输仍由调用方拥有。
    /// </summary>
    [Test]
    public async Task DisposalCancelsSharedDiscoveryAndRejectsNewLoads()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new UaTypeDiscoveryTransport(async (_, token) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException("Cancelled discovery must not finish normally.");
        });
        var loader = new UaComplexTypeLoader(transport);
        var pending = loader.LoadAsync(new UaNodeId(100, 1), timeout.Token).AsTask();
        await entered.Task.WaitAsync(timeout.Token);
        loader.Dispose();
        await Assert.ThrowsAsync<TaskCanceledException>(async () => await pending);
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await loader.LoadAsync(new UaNodeId(100, 1)));
        loader.Dispose();
    }

    /// <summary>
    /// 提供标准索引零及本用例声明的命名空间，不从被测缓存反推预期值。
    /// </summary>
    private static ReadResponse Namespaces(params string[] customUris)
    {
        var values = new string[customUris.Length + 1];
        values[0] = "http://opcfoundation.org/UA/";
        customUris.CopyTo(values, 1);
        return new ReadResponse { ResponseHeader = new(), Results = new[] { new UaDataValue(new UaVariant(UaBuiltInType.String, values, true)) } };
    }

    /// <summary>
    /// 通过真实源生成编码构造 DataTypeDefinition 服务值，验证发现器解码标准定义。
    /// </summary>
    private static ReadResponse Definition(string name, IUaEncodable definition)
    {
        return new ReadResponse
        {
            ResponseHeader = new(),
            Results = new[]
            {
                new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, UaMessageEncoding.EncodeExtension(definition))),
                new UaDataValue(new UaVariant(UaBuiltInType.QualifiedName, new UaQualifiedName(1, name))),
                new UaDataValue(new UaVariant(UaBuiltInType.Boolean, false))
            }
        };
    }
}
