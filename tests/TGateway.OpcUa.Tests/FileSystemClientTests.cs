using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 客户端面对标准方法的残缺或错误成功响应必须明确失败，分页取消必须释放已取得的续点。
/// </summary>
public sealed class FileSystemClientTests
{
    /// <summary>业务测试对象使用字符串身份，标准方法身份全部来自生成目录。</summary>
    private static readonly UaNodeId FileId = new("ClientFile", 1);

    /// <summary>服务级成功不能掩盖单项结果、参数身份或宽度错误。</summary>
    [TestCase("missing-results", TestName = "FileClientResponse_MissingResults")]
    [TestCase("extra-results", TestName = "FileClientResponse_ExtraResults")]
    [TestCase("null-result", TestName = "FileClientResponse_NullResult")]
    [TestCase("missing-output", TestName = "FileClientResponse_MissingOutput")]
    [TestCase("wrong-type", TestName = "FileClientResponse_WrongScalarWidth")]
    [TestCase("array", TestName = "FileClientResponse_ArrayForScalar")]
    [TestCase("input-count", TestName = "FileClientResponse_WrongInputStatusCount")]
    [TestCase("diagnostic-count", TestName = "FileClientResponse_WrongDiagnosticCount")]
    public async Task MalformedSuccessfulOpenResponsesAreRejected(string fault)
    {
        var result = new CallMethodResult { OutputArguments = new[] { UaVariant.FromUInt32(7) } };
        if (fault == "missing-output") result.OutputArguments = null;
        if (fault == "wrong-type") result.OutputArguments = new[] { UaVariant.FromUInt64(7) };
        if (fault == "array") result.OutputArguments = new[] { new UaVariant(UaBuiltInType.UInt32, new uint[] { 7 }, true) };
        if (fault == "input-count") result.InputArgumentResults = new uint[2];
        if (fault == "diagnostic-count") result.InputArgumentDiagnosticInfos = new UaDiagnosticInfo[2];
        var calls = 0;
        var transport = new UaTypeDiscoveryTransport((request, _) =>
        {
            var call = (CallRequest)request;
            Assert.That(call.MethodsToCall, Has.Length.EqualTo(1));
            Assert.That(call.MethodsToCall![0].MethodId, Is.EqualTo(UaNodeIds.FileTypeOpen));
            Assert.That(call.MethodsToCall[0].ObjectId, Is.EqualTo(FileId));
            Assert.That(call.MethodsToCall[0].InputArguments![0].Type, Is.EqualTo(UaBuiltInType.Byte));
            calls++;
            return Task.FromResult<IUaServiceResponse>(new CallResponse
            {
                Results = fault switch
                {
                    "missing-results" => null,
                    "extra-results" => new[] { result, result },
                    "null-result" => new[] { (CallMethodResult)null! },
                    _ => new[] { result }
                }
            });
        });
        var error = await Assert.ThrowsAsync<UaException>(async () => await new UaFileSystemClient(transport).OpenFileAsync(FileId, UaFileOpenMode.Read));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
        Assert.That(calls, Is.EqualTo(1));
    }

    /// <summary>错误ByteString长度与空创建身份都不能以成功默认值交给调用方。</summary>
    [TestCase(false, TestName = "FileClientResponse_ReadBeyondRequestedLength")]
    [TestCase(true, TestName = "FileClientResponse_NullCreatedNodeIdentity")]
    public async Task InvalidFileContentsOrCreatedIdentityFailDecoding(bool create)
    {
        var transport = new UaTypeDiscoveryTransport((_, _) => Task.FromResult<IUaServiceResponse>(new CallResponse
        {
            Results = new[] { new CallMethodResult { OutputArguments = create
                ? new[] { new UaVariant(UaBuiltInType.NodeId, default(UaNodeId)), UaVariant.FromUInt32(0) }
                : new[] { new UaVariant(UaBuiltInType.ByteString, new byte[3]) } } }
        }));
        var files = new UaFileSystemClient(transport);
        var error = await Assert.ThrowsAsync<UaException>(async () =>
        {
            if (create) await files.CreateFileAsync(FileId, "new.bin");
            else await files.ReadFileAsync(FileId, 1, 2);
        });
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
    }

    /// <summary>单项方法错误保留准确状态，不能由响应服务头的Good覆盖。</summary>
    [Test]
    public async Task PerMethodFailurePreservesTheExactStatusCode()
    {
        var transport = new UaTypeDiscoveryTransport((_, _) => Task.FromResult<IUaServiceResponse>(new CallResponse
        {
            Results = new[] { new CallMethodResult { StatusCode = UaStatusCodes.BadNotFound } }
        }));
        var error = await Assert.ThrowsAsync<UaException>(async () => await new UaFileSystemClient(transport).OpenFileAsync(FileId, UaFileOpenMode.Read));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadNotFound));
    }

    /// <summary>传输失败保留原状态并清理句柄；正文成功但Close失败时仍须报告释放失败，流保持调用方所有权。</summary>
    [TestCase(false, false, TestName = "FileDownload_CloseFailureIsReported")]
    [TestCase(false, true, TestName = "FileDownload_CloseFailurePreservesReadFailure")]
    [TestCase(true, false, TestName = "FileUpload_CloseFailureIsReported")]
    [TestCase(true, true, TestName = "FileUpload_CloseFailurePreservesWriteFailure")]
    public async Task TransferCleanupPreservesThePrimaryFailure(bool upload, bool bodyFailure)
    {
        var calls = 0;
        var closes = 0;
        var transport = new UaTypeDiscoveryTransport((request, cancellationToken) =>
        {
            calls++;
            var method = ((CallRequest)request).MethodsToCall![0];
            CallMethodResult result;
            if (method.MethodId == UaNodeIds.FileTypeOpen)
                result = new CallMethodResult { OutputArguments = new[] { UaVariant.FromUInt32(7) } };
            else if (method.MethodId == UaNodeIds.FileTypeClose)
            {
                closes++;
                Assert.That(cancellationToken.CanBeCanceled, Is.False);
                Assert.That(method.InputArguments![0].Value, Is.EqualTo(7u));
                result = new CallMethodResult { StatusCode = UaStatusCodes.BadTimeout };
            }
            else
            {
                Assert.That(method.MethodId, Is.EqualTo(upload ? UaNodeIds.FileTypeWrite : UaNodeIds.FileTypeRead));
                if (upload) Assert.That(method.InputArguments![1].Value, Is.EqualTo(new byte[] { 4, 5, 6 }));
                result = new CallMethodResult
                {
                    StatusCode = bodyFailure ? UaStatusCodes.BadOutOfRange : UaStatusCodes.Good,
                    OutputArguments = upload ? null : new[] { new UaVariant(UaBuiltInType.ByteString, Array.Empty<byte>()) }
                };
            }
            return Task.FromResult<IUaServiceResponse>(new CallResponse { Results = new[] { result } });
        });
        using var stream = upload ? new MemoryStream(new byte[] { 4, 5, 6 }) : new MemoryStream();
        var files = new UaFileSystemClient(transport);
        var error = await Assert.ThrowsAsync<UaException>(async () =>
        {
            if (upload) await files.UploadAsync(FileId, stream);
            else await files.DownloadAsync(FileId, stream);
        });
        Assert.That(error!.StatusCode, Is.EqualTo(bodyFailure ? UaStatusCodes.BadOutOfRange : UaStatusCodes.BadTimeout));
        Assert.That(calls, Is.EqualTo(3));
        Assert.That(closes, Is.EqualTo(1));
        Assert.That(stream.CanRead, Is.True);
    }

    /// <summary>分页取消释放原续点；释放本身失败时也必须保留原始取消，而非变成无关的清理错误。</summary>
    [TestCase(false, TestName = "FileClientBrowse_CancelReleasesContinuation")]
    [TestCase(true, TestName = "FileClientBrowse_ReleaseFailurePreservesCancellation")]
    public async Task BrowseCancellationAttemptsToReleaseTheOwnedContinuation(bool failRelease)
    {
        using var cancelled = new CancellationTokenSource();
        var releases = 0;
        var pages = 0;
        var point = new byte[] { 1, 2, 3 };
        var transport = new UaTypeDiscoveryTransport((request, cancellationToken) =>
        {
            if (request is BrowseRequest)
            {
                pages++;
                return Task.FromResult<IUaServiceResponse>(new BrowseResponse { Results = new[] { new BrowseResult { ContinuationPoint = point } } });
            }
            var next = (BrowseNextRequest)request;
            Assert.That(next.ContinuationPoints, Has.Length.EqualTo(1));
            Assert.That(next.ContinuationPoints![0], Is.EqualTo(point));
            if (next.ReleaseContinuationPoints)
            {
                releases++;
                Assert.That(cancellationToken.CanBeCanceled, Is.False);
                if (failRelease) throw new UaException(UaStatusCodes.BadTimeout, "The continuation cleanup request timed out.");
                return Task.FromResult<IUaServiceResponse>(new BrowseNextResponse { Results = new[] { new BrowseResult() } });
            }
            pages++;
            cancelled.Cancel();
            throw new OperationCanceledException(cancellationToken);
        });
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await new UaFileSystemClient(transport).FindChildAsync(FileId, "missing.bin", cancelled.Token));
        Assert.That(pages, Is.EqualTo(2));
        Assert.That(releases, Is.EqualTo(1));
    }
}
