using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>标准TrustList客户端，复用FileType分块传输，目录正文使用源生成Binary编码且不自动重放管理请求。</summary>
public sealed class UaTrustListClient
{
    /// <summary>现有逻辑会话由调用方管理，客户端不隐式创建管理身份。</summary>
    private readonly IUaServiceTransport _transport;
    /// <summary>六个继承文件方法共用既有响应验证和分块实现。</summary>
    private readonly UaFileSystemClient _files;
    /// <summary>原始远端目录身份，默认标准应用证书组实例。</summary>
    public UaNodeId NodeId { get; }
    /// <summary>完整读写编码的本地内存上限，不根据远端Size无限分配。</summary>
    public int MaximumBytes { get; }

    /// <summary>绑定已激活会话，可指定非默认组的标准TrustList实例，不依赖其子节点数字身份。</summary>
    public UaTrustListClient(IUaServiceTransport transport, UaNodeId nodeId = default, int blockSize = 65536, int maximumBytes = 4 * 1024 * 1024)
    {
        ArgumentNullException.ThrowIfNull(transport); ArgumentOutOfRangeException.ThrowIfLessThan(maximumBytes, 64);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maximumBytes, 32 * 1024 * 1024);
        _transport = transport; _files = new(transport, blockSize); MaximumBytes = maximumBytes; NodeId = nodeId.IsNull ? UaTrustListIds.Instance : nodeId;
    }

    /// <summary>按选择位打开只读快照，返回准确Session句柄；关闭和游标可使用Files入口。</summary>
    public async ValueTask<uint> OpenWithMasksAsync(uint masks, CancellationToken cancellationToken = default)
    {
        var output = await CallAsync("OpenWithMasks", new[] { UaVariant.FromUInt32(masks) }, cancellationToken).ConfigureAwait(false);
        var handle = output[0].GetUInt32(); if (handle == 0) throw InvalidResponse(); return handle;
    }
    /// <summary>提交已完整写入的目录文件；true要求调用ServerConfiguration.ApplyChanges，不隐式重放。</summary>
    public async ValueTask<bool> CloseAndUpdateAsync(uint handle, CancellationToken cancellationToken = default)
        => (await CallAsync("CloseAndUpdate", new[] { UaVariant.FromUInt32(handle) }, cancellationToken).ConfigureAwait(false))[0].GetBoolean();
    /// <summary>暂存单项证书，配置生效仍由调用方明确ApplyChanges，避免失败后重复副作用。</summary>
    public async ValueTask AddCertificateAsync(byte[]? certificate, bool trusted, CancellationToken cancellationToken = default)
        => _ = await CallAsync("AddCertificate", new[] { new UaVariant(UaBuiltInType.ByteString, certificate), UaVariant.FromBoolean(trusted) }, cancellationToken).ConfigureAwait(false);
    /// <summary>只按准确SHA1指纹暂存删除，不把显示名或主题当作证书身份。</summary>
    public async ValueTask RemoveCertificateAsync(string? thumbprint, bool trusted, CancellationToken cancellationToken = default)
        => _ = await CallAsync("RemoveCertificate", new[] { new UaVariant(UaBuiltInType.String, thumbprint), UaVariant.FromBoolean(trusted) }, cancellationToken).ConfigureAwait(false);
    /// <summary>继承的六个文件方法允许原句柄分块、定位、关闭及会话恢复后继续操作。</summary>
    public UaFileSystemClient Files => _files;

    /// <summary>完整下载有界快照，无论解码、取消或传输失败均尝试关闭本次取得的原句柄。</summary>
    public async ValueTask<TrustListDataType> ReadAsync(uint masks = (uint)TrustListMasks.All, CancellationToken cancellationToken = default)
    {
        var handle = await OpenWithMasksAsync(masks, cancellationToken).ConfigureAwait(false);
        try
        {
            using var stream = new MemoryStream();
            while (true)
            {
                var bytes = await _files.ReadFileAsync(NodeId, handle, _files.BlockSize, cancellationToken).ConfigureAwait(false);
                if (bytes.Length == 0) break;
                if (bytes.Length > MaximumBytes - stream.Length) throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The trust list exceeds the client byte limit.");
                stream.Write(bytes);
            }
            var value = (TrustListDataType)(UaMessageEncoding.DecodeExtension(new(new(UaBinaryEncodingIds.TrustListDataType), (byte)UaExtensionObjectEncodings.Binary, stream.ToArray()), Limits()) ?? throw InvalidResponse());
            if (value.SpecifiedLists != masks) throw InvalidResponse(); return value;
        }
        finally { await CloseBestEffortAsync(handle).ConfigureAwait(false); }
    }

    /// <summary>以准确Binary正文分块上传，普通Close只放弃；只有CloseAndUpdate成功才返回提交要求。</summary>
    public async ValueTask<bool> WriteAsync(TrustListDataType value, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(value); cancellationToken.ThrowIfCancellationRequested();
        var bytes = UaMessageEncoding.EncodeExtension(value, Limits()).Body!;
        if (bytes.Length > MaximumBytes) throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The trust list exceeds the client byte limit.");
        var handle = await _files.OpenFileAsync(NodeId, UaFileOpenMode.Write | UaFileOpenMode.EraseExisting, cancellationToken).ConfigureAwait(false);
        var closed = false;
        try
        {
            for (var offset = 0; offset < bytes.Length; offset += _files.BlockSize)
                await _files.WriteFileAsync(NodeId, handle, bytes.AsSpan(offset, Math.Min(_files.BlockSize, bytes.Length - offset)).ToArray(), cancellationToken).ConfigureAwait(false);
            var required = await CloseAndUpdateAsync(handle, cancellationToken).ConfigureAwait(false); closed = true; return required;
        }
        finally { if (!closed) await CloseBestEffortAsync(handle).ConfigureAwait(false); }
    }

    /// <summary>按标准BrowseName定位方法，签名和线型验证消费源生成目录，远端失败只发送一次。</summary>
    private async ValueTask<UaVariant[]> CallAsync(string name, UaVariant[] inputs, CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); UaTrustListMethod? selected = null;
        foreach (var method in UaTrustListDeclarations.Layouts[0].Methods) if (method.Name == name) { selected = method; break; }
        if (selected is not { } descriptor) throw new UaException(UaStatusCodes.BadMethodInvalid, "The trust list method is unknown.");
        var paths = await _transport.TranslateBrowsePathsToNodeIdsAsync(new() { BrowsePaths = new[] { new BrowsePath { StartingNode = NodeId,
            RelativePath = new() { Elements = new[] { new RelativePathElement { ReferenceTypeId = UaNodeIds.HasComponent, TargetName = new(0, name) } } } } } }, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested(); if (paths.ResponseHeader == null) throw InvalidResponse(); Good(paths.ResponseHeader.ServiceResult);
        if (paths.Results is not { Length: 1 } results || results[0] == null) throw InvalidResponse(); Good(results[0].StatusCode);
        if (results[0].Targets is not { Length: 1 } targets || targets[0] == null || targets[0].RemainingPathIndex != uint.MaxValue
            || targets[0].TargetId.ServerIndex != 0 || !string.IsNullOrEmpty(targets[0].TargetId.NamespaceUri) || targets[0].TargetId.NodeId.IsNull) throw InvalidResponse();
        var response = await _transport.CallAsync(new() { MethodsToCall = new[] { new CallMethodRequest { ObjectId = NodeId,
            MethodId = targets[0].TargetId.NodeId, InputArguments = inputs } } }, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested(); if (response.ResponseHeader == null) throw InvalidResponse(); Good(response.ResponseHeader.ServiceResult);
        if (response.Results is not { Length: 1 } called || called[0] == null) throw InvalidResponse(); var result = called[0]; Good(result.StatusCode);
        if (result.InputArgumentResults is { Length: > 0 } statuses && statuses.Length != inputs.Length
            || result.InputArgumentDiagnosticInfos is { Length: > 0 } diagnostics && diagnostics.Length != inputs.Length) throw InvalidResponse();
        if (result.InputArgumentResults != null) foreach (var status in result.InputArgumentResults) Good(status);
        var output = result.OutputArguments ?? Array.Empty<UaVariant>(); if (output.Length != descriptor.Outputs.Length) throw InvalidResponse();
        for (var index = 0; index < output.Length; index++)
        {
            var value = output[index]; if (value.IsArray || value.Dimensions != null) throw InvalidResponse();
            if (descriptor.Outputs[index].DataType == UaNodeIds.UInt32 ? value.Type != UaBuiltInType.UInt32 || value.Value is not uint
                : value.Type != UaBuiltInType.Boolean || value.Value is not bool) throw InvalidResponse();
        }
        return output;
    }
    /// <summary>清理使用独立有界令牌，原调用取消不遗留句柄，清理错误不覆盖原业务错误。</summary>
    private async ValueTask CloseBestEffortAsync(uint handle)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await _files.CloseFileAsync(NodeId, handle, timeout.Token).ConfigureAwait(false); }
        catch (Exception error) when (error is UaException or IOException or OperationCanceledException or ObjectDisposedException) { }
    }
    /// <summary>同一配额约束编解码和下载累计量，防止数组声明绕过正文限制。</summary>
    private UaEncodingLimits Limits() => new(MaximumBytes, MaximumBytes, 256);
    /// <summary>保留准确远端状态，未知Good细分类仍可成功。</summary>
    private static void Good(uint status) { if ((status & UaStatusCodeMasks.Severity) != 0) throw new UaException(status, "The trust list operation failed."); }
    /// <summary>损坏响应不能被解释成空目录或成功更新。</summary>
    private static UaException InvalidResponse() => new(UaStatusCodes.BadDecodingError, "The trust list response violates its standard contract.");
}
