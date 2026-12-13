using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>以独立协议响应验证临时传输客户端的有界读取、完成状态、损坏输出和清理错误合同。</summary>
public sealed class TemporaryFileClientTests
{
    /// <summary>测试业务身份全部具名，标准方法及状态使用源生成常量。</summary>
    private static readonly UaNodeId TransferId = new("ClientTransfer", 1), FileId = new("GeneratedFile", 1),
        CompletionId = new("Completion", 1), StateId = new("CompletionState", 1);

    /// <summary>即使后继签名损坏，只要文件及句柄已取得，就必须用独立有界令牌Close且不重放Generate。</summary>
    [TestCase("missing-completion", true, TestName = "TemporaryGenerate_MissingCompletionClosesKnownHandle")]
    [TestCase("wrong-completion", true, TestName = "TemporaryGenerate_WrongCompletionClosesKnownHandle")]
    [TestCase("extra-output", true, TestName = "TemporaryGenerate_ExtraOutputClosesKnownHandle")]
    [TestCase("input-count", true, TestName = "TemporaryGenerate_InputCountClosesKnownHandle")]
    [TestCase("diagnostic-count", true, TestName = "TemporaryGenerate_DiagnosticCountClosesKnownHandle")]
    [TestCase("missing-handle", false, TestName = "TemporaryGenerate_MissingHandleCannotInventCleanup")]
    [TestCase("wide-handle", false, TestName = "TemporaryGenerate_WrongWidthCannotInventCleanup")]
    [TestCase("array-handle", false, TestName = "TemporaryGenerate_ArrayHandleCannotInventCleanup")]
    [TestCase("null-file", false, TestName = "TemporaryGenerate_NullIdentityCannotInventCleanup")]
    public async Task MalformedGenerationPreservesKnownResourceOwnership(string fault, bool canClose)
    {
        var result = new CallMethodResult { OutputArguments = GenerationOutputs(false) };
        if (fault == "missing-completion") result.OutputArguments = GenerationOutputs(true);
        if (fault == "wrong-completion") result.OutputArguments![2] = UaVariant.FromUInt32(1);
        if (fault == "extra-output") result.OutputArguments = new[] { Node(FileId), UaVariant.FromUInt32(0), Node(default), Node(default) };
        if (fault == "input-count") result.InputArgumentResults = new uint[2];
        if (fault == "diagnostic-count") result.InputArgumentDiagnosticInfos = new UaDiagnosticInfo[2];
        if (fault == "missing-handle") result.OutputArguments = new[] { Node(FileId) };
        if (fault == "wide-handle") result.OutputArguments![1] = UaVariant.FromUInt64(0);
        if (fault == "array-handle") result.OutputArguments![1] = new UaVariant(UaBuiltInType.UInt32, new uint[] { 0 }, true);
        if (fault == "null-file") result.OutputArguments![0] = Node(default);
        var generates = 0;
        var closes = 0;
        var transport = new UaTypeDiscoveryTransport((request, token) =>
        {
            var method = Method(request);
            if (method.MethodId == UaNodeIds.FileTypeClose)
            {
                closes++;
                Assert.That(method.ObjectId, Is.EqualTo(FileId));
                Assert.That(method.InputArguments![0].Value, Is.EqualTo(0u));
                Assert.That(token.CanBeCanceled, Is.True);
                Assert.That(token.IsCancellationRequested, Is.False);
                return Task.FromResult<IUaServiceResponse>(Reply());
            }
            Assert.That(method.MethodId, Is.EqualTo(UaNodeIds.TemporaryFileTransferTypeGenerateFileForRead));
            generates++;
            return Task.FromResult<IUaServiceResponse>(new CallResponse { ResponseHeader = new ResponseHeader(), Results = new[] { result } });
        });
        var client = new UaTemporaryFileTransferClient(transport, TransferId);
        var error = await Assert.ThrowsAsync<UaException>(async () => await client.GenerateForReadAsync());
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(generates, Is.EqualTo(1));
        Assert.That(closes, Is.EqualTo(canClose ? 1 : 0));
    }

    /// <summary>短的非空Read继续读取，零预算只允许空文件，超限块不写入调用者流。</summary>
    [TestCase(0, 0, false, TestName = "TemporaryDownload_ZeroBudgetEmpty")]
    [TestCase(0, 1, true, TestName = "TemporaryDownload_ZeroBudgetNonempty")]
    [TestCase(3, 3, false, TestName = "TemporaryDownload_ExactBudgetShortReads")]
    [TestCase(3, 4, true, TestName = "TemporaryDownload_OnePastBudgetDoesNotReachDestination")]
    public async Task DownloadChecksExactByteBoundaryAndDoesNotTreatShortReadAsEof(long maximumBytes, int size, bool fails)
    {
        var lengths = new List<int>();
        var reads = 0;
        var closes = 0;
        var transport = new UaTypeDiscoveryTransport((request, _) =>
        {
            var method = Method(request);
            if (method.MethodId == UaNodeIds.TemporaryFileTransferTypeGenerateFileForRead) return Response(Reply(GenerationOutputs(false)));
            if (method.MethodId == UaNodeIds.FileTypeClose) { closes++; return Response(Reply()); }
            Assert.That(method.MethodId, Is.EqualTo(UaNodeIds.FileTypeRead));
            lengths.Add(method.InputArguments![1].GetInt32());
            var data = reads < size ? new[] { checked((byte)(++reads)) } : Array.Empty<byte>();
            return Response(Reply(new UaVariant(UaBuiltInType.ByteString, data)));
        });
        var client = new UaTemporaryFileTransferClient(transport, TransferId, new UaTemporaryFileClientOptions { BlockSize = 4 });
        using var destination = new MemoryStream();
        if (fails)
        {
            var error = await Assert.ThrowsAsync<UaException>(async () => await client.DownloadAsync(destination, maximumBytes));
            Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadOutOfRange));
        }
        else await client.DownloadAsync(destination, maximumBytes);
        Assert.That(destination.ToArray(), Is.EqualTo(size == 0 || maximumBytes == 0 ? Array.Empty<byte>() : new byte[] { 1, 2, 3 }));
        Assert.That(destination.CanWrite, Is.True);
        Assert.That(lengths, Has.Count.EqualTo(fails ? size : size + 1));
        Assert.That(lengths[^1], Is.EqualTo(1));
        Assert.That(closes, Is.EqualTo(1));
    }

    /// <summary>持续非空短读在最大Read次数停止，不无限消耗对端或把没有EOF的文件伪报成功。</summary>
    [Test]
    public async Task DownloadReadCallBudgetIncludesEofProbe()
    {
        var reads = 0;
        var closes = 0;
        var transport = new UaTypeDiscoveryTransport((request, _) =>
        {
            var method = Method(request);
            if (method.MethodId == UaNodeIds.TemporaryFileTransferTypeGenerateFileForRead) return Response(Reply(GenerationOutputs(false)));
            if (method.MethodId == UaNodeIds.FileTypeClose) { closes++; return Response(Reply()); }
            reads++;
            return Response(Reply(new UaVariant(UaBuiltInType.ByteString, new byte[] { 7 })));
        });
        using var destination = new MemoryStream();
        var client = new UaTemporaryFileTransferClient(transport, TransferId, new UaTemporaryFileClientOptions { MaximumReadCalls = 2 });
        var error = await Assert.ThrowsAsync<UaException>(async () => await client.DownloadAsync(destination, 100));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
        Assert.That(reads, Is.EqualTo(2));
        Assert.That(destination.ToArray(), Is.EqualTo(new byte[] { 7, 7 }));
        Assert.That(closes, Is.EqualTo(1));
    }

    /// <summary>业务失败与清理失败分别保留，不能吞掉第二个故障或用它覆盖原状态。</summary>
    [Test]
    public async Task DownloadPreservesBothReadAndCleanupFailures()
    {
        var closes = 0;
        var transport = new UaTypeDiscoveryTransport((request, token) =>
        {
            var method = Method(request);
            if (method.MethodId == UaNodeIds.TemporaryFileTransferTypeGenerateFileForRead) return Response(Reply(GenerationOutputs(false)));
            if (method.MethodId == UaNodeIds.FileTypeClose) { closes++; Assert.That(token.IsCancellationRequested, Is.False); }
            return Response(new CallResponse
            {
                ResponseHeader = new ResponseHeader(),
                Results = new[] { new CallMethodResult { StatusCode = method.MethodId == UaNodeIds.FileTypeClose
                ? UaStatusCodes.BadResourceUnavailable : UaStatusCodes.BadNotFound } }
            });
        });
        using var destination = new MemoryStream();
        var error = await Assert.ThrowsAsync<AggregateException>(async () => await new UaTemporaryFileTransferClient(transport, TransferId).DownloadAsync(destination, 10));
        Assert.That(error!.InnerExceptions, Has.Count.EqualTo(2));
        Assert.That(((UaException)error.InnerExceptions[0]).StatusCode, Is.EqualTo(UaStatusCodes.BadNotFound));
        Assert.That(((UaException)error.InnerExceptions[1]).StatusCode, Is.EqualTo(UaStatusCodes.BadResourceUnavailable));
        Assert.That(destination.Length, Is.Zero);
        Assert.That(closes, Is.EqualTo(1));
    }

    /// <summary>Generate成功后请求立即取消仍用独立期限Close，清理期限自身到期会明确报告。</summary>
    [TestCase(false, TestName = "TemporaryCancel_CleanupIgnoresOriginalCancellation")]
    [TestCase(true, TestName = "TemporaryCancel_CleanupDeadlineIsEnforced")]
    public async Task GenerationCancellationUsesIndependentBoundedCleanup(bool stallCleanup)
    {
        using var cancelled = new CancellationTokenSource();
        var generates = 0;
        var closes = 0;
        var transport = new UaTypeDiscoveryTransport(async (request, token) =>
        {
            var method = Method(request);
            if (method.MethodId == UaNodeIds.TemporaryFileTransferTypeGenerateFileForWrite)
            {
                generates++;
                cancelled.Cancel();
                return Reply(GenerationOutputs(true));
            }
            Assert.That(method.MethodId, Is.EqualTo(UaNodeIds.FileTypeClose));
            closes++;
            Assert.That(token, Is.Not.EqualTo(cancelled.Token));
            Assert.That(token.IsCancellationRequested, Is.False);
            if (stallCleanup) await Task.Delay(Timeout.Infinite, token);
            return Reply();
        });
        var client = new UaTemporaryFileTransferClient(transport, TransferId, new UaTemporaryFileClientOptions { CleanupTimeout = TimeSpan.FromMilliseconds(20) });
        if (stallCleanup)
        {
            var error = await Assert.ThrowsAsync<AggregateException>(async () => await client.GenerateForWriteAsync(cancellationToken: cancelled.Token));
            Assert.That(error!.InnerExceptions[0], Is.InstanceOf<OperationCanceledException>());
            Assert.That(error.InnerExceptions[1], Is.InstanceOf<OperationCanceledException>());
        }
        else await Assert.ThrowsAsync<OperationCanceledException>(async () => await client.GenerateForWriteAsync(cancellationToken: cancelled.Token));
        Assert.That(generates, Is.EqualTo(1));
        Assert.That(closes, Is.EqualTo(1));
    }

    /// <summary>非空完成状态机准确解析CurrentState/Id；错误、非终态耗尽及读取错误都关闭原文件。</summary>
    [TestCase("ready", TestName = "TemporaryCompletion_IdleThenReadTransfer")]
    [TestCase("error", TestName = "TemporaryCompletion_ErrorClosesHandle")]
    [TestCase("pending", TestName = "TemporaryCompletion_PollBudgetClosesHandle")]
    [TestCase("bad-read", TestName = "TemporaryCompletion_BadStateValueClosesHandle")]
    public async Task AsyncReadCompletionUsesExactStandardStateAndBoundedPolls(string mode)
    {
        var translates = 0;
        var polls = 0;
        var closes = 0;
        var transport = new UaTypeDiscoveryTransport((request, _) =>
        {
            if (request is TranslateBrowsePathsToNodeIdsRequest translate)
            {
                translates++;
                Assert.That(translate.BrowsePaths![0].StartingNode, Is.EqualTo(CompletionId));
                var path = translate.BrowsePaths[0].RelativePath.Elements!;
                Assert.That(path, Has.Length.EqualTo(2));
                Assert.That(path[0].TargetName, Is.EqualTo(new UaQualifiedName(0, "CurrentState")));
                Assert.That(path[0].ReferenceTypeId, Is.EqualTo(UaNodeIds.HasComponent));
                Assert.That(path[1].TargetName, Is.EqualTo(new UaQualifiedName(0, "Id")));
                Assert.That(path[1].ReferenceTypeId, Is.EqualTo(UaNodeIds.HasProperty));
                return Response(new TranslateBrowsePathsToNodeIdsResponse
                {
                    ResponseHeader = new ResponseHeader(),
                    Results = new[] { new BrowsePathResult
                {
                    Targets = new[] { new BrowsePathTarget { TargetId = new UaExpandedNodeId(StateId), RemainingPathIndex = uint.MaxValue } }
                } }
                });
            }
            if (request is ReadRequest read)
            {
                polls++;
                Assert.That(read.NodesToRead![0].NodeId, Is.EqualTo(StateId));
                Assert.That(read.NodesToRead[0].AttributeId, Is.EqualTo(UaAttributeIds.Value));
                var state = mode == "error" ? UaNodeIds.FileTransferStateMachineTypeError
                    : mode == "ready" && polls == 2 ? UaNodeIds.FileTransferStateMachineTypeReadTransfer : UaNodeIds.FileTransferStateMachineTypeIdle;
                return Response(new ReadResponse
                {
                    ResponseHeader = new ResponseHeader(),
                    Results = new[] { new UaDataValue(Node(state),
                    mode == "bad-read" ? UaStatusCodes.BadNotFound : UaStatusCodes.Good) }
                });
            }
            var method = Method(request);
            if (method.MethodId == UaNodeIds.FileTypeClose) { closes++; return Response(Reply()); }
            return Response(Reply(Node(FileId), UaVariant.FromUInt32(0), Node(CompletionId)));
        });
        var client = new UaTemporaryFileTransferClient(transport, TransferId, new UaTemporaryFileClientOptions
        {
            CompletionPollInterval = TimeSpan.FromMilliseconds(1),
            MaximumCompletionPolls = 2
        });
        if (mode == "ready")
        {
            await using var file = await client.GenerateForReadAsync();
            Assert.That(file.CompletionStateMachine, Is.EqualTo(CompletionId));
            Assert.That(file.FileHandle, Is.Zero);
        }
        else
        {
            var error = await Assert.ThrowsAsync<UaException>(async () => await client.GenerateForReadAsync());
            Assert.That(error!.StatusCode, Is.EqualTo(mode switch
            {
                "error" => UaStatusCodes.BadInvalidState,
                "pending" => UaStatusCodes.BadTimeout,
                _ => UaStatusCodes.BadNotFound
            }));
        }
        Assert.That(translates, Is.EqualTo(1));
        Assert.That(polls, Is.EqualTo(mode is "ready" or "pending" ? 2 : 1));
        Assert.That(closes, Is.EqualTo(1));
    }

    /// <summary>上传仅在空EOF及全部预算通过后提交，超限数据不会发送；源流不转移所有权。</summary>
    [TestCase(0, 0, 1, false, TestName = "TemporaryUpload_ZeroBudgetEmptyCommits")]
    [TestCase(0, 1, 1, true, TestName = "TemporaryUpload_ZeroBudgetRejectsNonempty")]
    [TestCase(2, 2, 1, false, TestName = "TemporaryUpload_ExactByteAndWriteBudget")]
    [TestCase(2, 3, 2, true, TestName = "TemporaryUpload_OnePastByteBudgetDiscards")]
    [TestCase(4, 4, 1, true, TestName = "TemporaryUpload_WriteCallBudgetDiscards")]
    public async Task UploadCommitsOnlyAfterAllByteAndWriteBudgetsPass(long maximum, int size, int maximumWrites, bool fails)
    {
        var writes = 0;
        var commits = 0;
        var closes = 0;
        var sent = new List<byte>();
        var transport = new UaTypeDiscoveryTransport((request, _) =>
        {
            var method = Method(request);
            if (method.MethodId == UaNodeIds.TemporaryFileTransferTypeGenerateFileForWrite) return Response(Reply(GenerationOutputs(true)));
            if (method.MethodId == UaNodeIds.FileTypeClose) { closes++; return Response(Reply()); }
            if (method.MethodId == UaNodeIds.TemporaryFileTransferTypeCloseAndCommit) { commits++; return Response(Reply(Node(default))); }
            Assert.That(method.MethodId, Is.EqualTo(UaNodeIds.FileTypeWrite));
            writes++;
            sent.AddRange((byte[])method.InputArguments![1].Value!);
            return Response(Reply());
        });
        var body = new byte[size];
        for (var index = 0; index < size; index++) body[index] = (byte)(index + 1);
        using var source = new MemoryStream(body);
        var client = new UaTemporaryFileTransferClient(transport, TransferId, new UaTemporaryFileClientOptions { BlockSize = 2, MaximumWriteCalls = maximumWrites });
        if (fails)
        {
            var error = await Assert.ThrowsAsync<UaException>(async () => await client.UploadAsync(source, maximum));
            Assert.That(error!.StatusCode, Is.EqualTo(maximum == 4 ? UaStatusCodes.BadEncodingLimitsExceeded : UaStatusCodes.BadOutOfRange));
        }
        else await client.UploadAsync(source, maximum);
        Assert.That(commits, Is.EqualTo(fails ? 0 : 1));
        Assert.That(closes, Is.EqualTo(fails ? 1 : 0));
        Assert.That(writes, Is.EqualTo(size == 0 || maximum == 0 ? 0 : 1));
        Assert.That(sent, Is.EqualTo(size == 0 || maximum == 0 ? Array.Empty<byte>() : new byte[] { 1, 2 }));
        Assert.That(source.CanRead, Is.True);
    }

    /// <summary>服务明确接受提交后句柄已终结；后继错误输出或异步Error不能触发再次Commit或普通Close。</summary>
    [TestCase("complete", TestName = "TemporaryCommit_AsyncIdleCompletesOnce")]
    [TestCase("state-error", TestName = "TemporaryCommit_AsyncErrorDoesNotReplayOrClose")]
    [TestCase("bad-output", TestName = "TemporaryCommit_MalformedAcceptedResultDoesNotReplayOrClose")]
    public async Task AcceptedCommitTerminatesHandleBeforeCompletionObservation(string mode)
    {
        var commits = 0;
        var closes = 0;
        var polls = 0;
        var transport = new UaTypeDiscoveryTransport((request, _) =>
        {
            if (request is TranslateBrowsePathsToNodeIdsRequest)
                return Response(new TranslateBrowsePathsToNodeIdsResponse
                {
                    ResponseHeader = new ResponseHeader(),
                    Results = new[] { new BrowsePathResult
                {
                    Targets = new[] { new BrowsePathTarget { TargetId = new UaExpandedNodeId(StateId), RemainingPathIndex = uint.MaxValue } }
                } }
                });
            if (request is ReadRequest)
            {
                polls++;
                return Response(new ReadResponse
                {
                    ResponseHeader = new ResponseHeader(),
                    Results = new[] { new UaDataValue(Node(mode == "complete"
                    ? UaNodeIds.FileTransferStateMachineTypeIdle : UaNodeIds.FileTransferStateMachineTypeError)) }
                });
            }
            var method = Method(request);
            if (method.MethodId == UaNodeIds.TemporaryFileTransferTypeGenerateFileForWrite) return Response(Reply(GenerationOutputs(true)));
            if (method.MethodId == UaNodeIds.FileTypeClose) { closes++; return Response(Reply()); }
            Assert.That(method.MethodId, Is.EqualTo(UaNodeIds.TemporaryFileTransferTypeCloseAndCommit));
            Assert.That(method.InputArguments![0].GetUInt32(), Is.Zero);
            commits++;
            return Response(mode == "bad-output" ? Reply(UaVariant.FromUInt32(7)) : Reply(Node(CompletionId)));
        });
        await using var file = await new UaTemporaryFileTransferClient(transport, TransferId).GenerateForWriteAsync();
        if (mode == "complete") Assert.That(await file.CommitAsync(), Is.EqualTo(CompletionId));
        else
        {
            var error = await Assert.ThrowsAsync<UaException>(async () => await file.CommitAsync());
            Assert.That(error!.StatusCode, Is.EqualTo(mode == "state-error" ? UaStatusCodes.BadInvalidState : UaStatusCodes.BadDecodingError));
        }
        var replay = await Assert.ThrowsAsync<UaException>(async () => await file.CommitAsync());
        Assert.That(replay!.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidState));
        await file.CloseAsync();
        Assert.That(commits, Is.EqualTo(1));
        Assert.That(closes, Is.Zero);
        Assert.That(polls, Is.EqualTo(mode == "bad-output" ? 0 : 1));
    }

    /// <summary>状态读取取消后必须独立Close原句柄，不能重试Generate或将业务取消令牌交给清理。</summary>
    [Test]
    public async Task CancelledCompletionObservationClosesOriginalGeneratedFile()
    {
        using var cancelled = new CancellationTokenSource();
        var closes = 0;
        var generates = 0;
        var transport = new UaTypeDiscoveryTransport((request, token) =>
        {
            if (request is TranslateBrowsePathsToNodeIdsRequest)
                return Response(new TranslateBrowsePathsToNodeIdsResponse
                {
                    ResponseHeader = new ResponseHeader(),
                    Results = new[] { new BrowsePathResult
                {
                    Targets = new[] { new BrowsePathTarget { TargetId = new UaExpandedNodeId(StateId), RemainingPathIndex = uint.MaxValue } }
                } }
                });
            if (request is ReadRequest)
            {
                cancelled.Cancel();
                token.ThrowIfCancellationRequested();
            }
            var method = Method(request);
            if (method.MethodId == UaNodeIds.FileTypeClose)
            {
                closes++;
                Assert.That(token.IsCancellationRequested, Is.False);
                Assert.That(method.ObjectId, Is.EqualTo(FileId));
                return Response(Reply());
            }
            generates++;
            return Response(Reply(Node(FileId), UaVariant.FromUInt32(0), Node(CompletionId)));
        });
        var client = new UaTemporaryFileTransferClient(transport, TransferId);
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await client.GenerateForReadAsync(cancellationToken: cancelled.Token));
        Assert.That(generates, Is.EqualTo(1));
        Assert.That(closes, Is.EqualTo(1));
    }

    /// <summary>构造一项真实标准Call结果，不根据被测客户端实现推导输出。</summary>
    private static CallResponse Reply(params UaVariant[] outputs) => new()
    {
        ResponseHeader = new ResponseHeader(),
        Results = new[] { new CallMethodResult { OutputArguments = outputs } }
    };

    /// <summary>读生成固定三输出，写生成固定两输出，并使用合法的零UInt32句柄验证无额外假设。</summary>
    private static UaVariant[] GenerationOutputs(bool writing) => writing ? new[] { Node(FileId), UaVariant.FromUInt32(0) }
        : new[] { Node(FileId), UaVariant.FromUInt32(0), Node(default) };

    /// <summary>业务NodeId始终使用正确标量Variant标签。</summary>
    private static UaVariant Node(UaNodeId id) => new(UaBuiltInType.NodeId, id);

    /// <summary>向脚本化传输返回已完成的服务响应，保留具体响应对象。</summary>
    private static Task<IUaServiceResponse> Response(IUaServiceResponse response) => Task.FromResult(response);

    /// <summary>每个请求必须是单项标准Call，防止测试默许重放或隐含批量副作用。</summary>
    private static CallMethodRequest Method(IUaServiceRequest request)
    {
        Assert.That(request, Is.InstanceOf<CallRequest>());
        var call = (CallRequest)request;
        Assert.That(call.MethodsToCall, Has.Length.EqualTo(1));
        return call.MethodsToCall![0];
    }
}
