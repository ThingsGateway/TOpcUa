using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>标准ConfigurationFile客户端，复用源生成方法合同和FileType分块，不重放管理副作用。</summary>
public sealed class UaConfigurationFileClient
{
    /// <summary>外部已激活的真实Session由调用方拥有。</summary>
    private readonly IUaServiceTransport _transport;
    /// <summary>继承六方法沿现有严格响应校验，特殊方法使用同一编译期签名。</summary>
    private readonly UaFileSystemClient _files;
    /// <summary>文件实例可由Browse获得，缺省使用标准服务器配置实例。</summary>
    public UaNodeId NodeId { get; }
    /// <summary>累计下载和完整上传预算，不相信远端声明长度。</summary>
    public int MaximumBytes { get; }
    /// <summary>打开、读写、游标和关闭接口保留真实Session句柄。</summary>
    public UaFileSystemClient Files => _files;

    /// <summary>通过标准属性路径读取实际生效版本，上传前由调用者明确取得乐观并发条件。</summary>
    public async ValueTask<uint> ReadVersionAsync(CancellationToken cancellationToken = default)
    {
        var property = await ResolveAsync("CurrentVersion", UaNodeIds.HasProperty, cancellationToken).ConfigureAwait(false);
        var response = await _transport.ReadAsync(new() { NodesToRead = new[] { new ReadValueId { NodeId = property, AttributeId = UaAttributeIds.Value } } }, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested(); if (response.ResponseHeader == null) throw InvalidResponse(); Good(response.ResponseHeader.ServiceResult);
        if (response.Results is not { Length: 1 } values) throw InvalidResponse(); Good(values[0].StatusCode);
        if (values[0].Value is not { } value || value.Type != UaBuiltInType.UInt32 || value.IsArray || value.Dimensions != null || value.Value is not uint version) throw InvalidResponse();
        return version;
    }

    /// <summary>绑定现有传输并固定本地分块和总量预算，不隐式登录管理员。</summary>
    public UaConfigurationFileClient(IUaServiceTransport transport, UaNodeId nodeId = default, int blockSize = 65536, int maximumBytes = 16 * 1024 * 1024)
    {
        ArgumentNullException.ThrowIfNull(transport); ArgumentOutOfRangeException.ThrowIfLessThan(maximumBytes, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maximumBytes, 64 * 1024 * 1024);
        if (blockSize > maximumBytes) throw new ArgumentOutOfRangeException(nameof(blockSize));
        _transport = transport; _files = new(transport, blockSize); MaximumBytes = maximumBytes;
        NodeId = nodeId.IsNull ? UaConfigurationFileIds.Instance : nodeId;
    }

    /// <summary>文件Size按标准可能不支持，下载持续读到EOF并检查累计量。</summary>
    public async ValueTask<byte[]> ReadAsync(CancellationToken cancellationToken = default)
    {
        var handle = await _files.OpenFileAsync(NodeId, UaFileOpenMode.Read, cancellationToken).ConfigureAwait(false); var completed = false;
        try
        {
            using var stream = new MemoryStream();
            while (true)
            {
                var data = await _files.ReadFileAsync(NodeId, handle, _files.BlockSize, cancellationToken).ConfigureAwait(false);
                if (data.Length == 0) break;
                if (data.Length > MaximumBytes - stream.Length) throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The configuration file exceeds the client byte limit.");
                stream.Write(data);
            }
            var result = stream.ToArray(); completed = true; return result;
        }
        finally
        {
            if (completed)
            {
                using var closeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await _files.CloseFileAsync(NodeId, handle, closeTimeout.Token).ConfigureAwait(false);
            }
            else await CloseBestEffortAsync(handle).ConfigureAwait(false);
        }
    }

    /// <summary>按完整目标、准确版本和毫秒期限提交已写句柄，Uncertain保留逐目标结果供调用方处理。</summary>
    public async ValueTask<UaConfigurationUpdateResult> CloseAndUpdateAsync(uint handle, uint versionToUpdate,
        ReadOnlyMemory<ConfigurationUpdateTargetType> targets, TimeSpan revertAfterTime = default, TimeSpan restartDelayTime = default,
        CancellationToken cancellationToken = default)
    {
        if (handle == 0) throw new ArgumentOutOfRangeException(nameof(handle));
        ValidateTargets(targets);
        if (revertAfterTime < TimeSpan.Zero || restartDelayTime < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(revertAfterTime));
        var encoded = new UaExtensionObject[targets.Length];
        for (var index = 0; index < encoded.Length; index++)
        {
            var target = targets.Span[index];
            encoded[index] = UaMessageEncoding.EncodeExtension(target);
        }
        var result = await CallAsync("CloseAndUpdate", new[] { UaVariant.FromUInt32(handle), UaVariant.FromUInt32(versionToUpdate),
            new(UaBuiltInType.ExtensionObject, encoded, true), new(UaBuiltInType.Double, revertAfterTime.TotalMilliseconds), new(UaBuiltInType.Double, restartDelayTime.TotalMilliseconds) }, cancellationToken).ConfigureAwait(false);
        var output = result.OutputArguments!;
        if (output[0].Type != UaBuiltInType.StatusCode || !output[0].IsArray || output[0].Dimensions != null || output[0].Value is not uint[] statuses || statuses.Length != targets.Length
            || output[1].Type != UaBuiltInType.UInt32 || output[1].IsArray || output[1].Dimensions != null || output[1].Value is not uint version
            || output[2].Type != UaBuiltInType.Guid || output[2].IsArray || output[2].Dimensions != null || output[2].Value is not Guid id) throw InvalidResponse();
        var anyFailure = Array.Exists(statuses, static status => status != UaStatusCodes.Good);
        if (result.StatusCode == UaStatusCodes.Uncertain ? !anyFailure || version != 0 || id != Guid.Empty : anyFailure || version == versionToUpdate) throw InvalidResponse();
        return new(result.StatusCode, statuses, version, id);
    }

    /// <summary>有界分块上传后明确CloseAndUpdate；失败只尝试关闭本次句柄，不自动重发更新。</summary>
    public async ValueTask<UaConfigurationUpdateResult> WriteAsync(ReadOnlyMemory<byte> configuration, uint versionToUpdate,
        ReadOnlyMemory<ConfigurationUpdateTargetType> targets, TimeSpan revertAfterTime = default, TimeSpan restartDelayTime = default,
        CancellationToken cancellationToken = default)
    {
        if (configuration.Length > MaximumBytes) throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The configuration file exceeds the client byte limit.");
        ValidateTargets(targets);
        if (revertAfterTime < TimeSpan.Zero || restartDelayTime < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(revertAfterTime));
        var handle = await _files.OpenFileAsync(NodeId, UaFileOpenMode.Write | UaFileOpenMode.EraseExisting, cancellationToken).ConfigureAwait(false);
        var closed = false;
        try
        {
            for (var offset = 0; offset < configuration.Length; offset += _files.BlockSize)
                await _files.WriteFileAsync(NodeId, handle, configuration.Slice(offset, Math.Min(_files.BlockSize, configuration.Length - offset)).ToArray(), cancellationToken).ConfigureAwait(false);
            var result = await CloseAndUpdateAsync(handle, versionToUpdate, targets, revertAfterTime, restartDelayTime, cancellationToken).ConfigureAwait(false);
            closed = true; return result;
        }
        finally { if (!closed) await CloseBestEffortAsync(handle).ConfigureAwait(false); }
    }

    /// <summary>调用者重连成功后显式确认准确身份，不把任意Guid或空身份解释为当前更新。</summary>
    public async ValueTask ConfirmUpdateAsync(Guid updateId, CancellationToken cancellationToken = default)
    {
        if (updateId == Guid.Empty) throw new ArgumentException("A nonempty configuration update identifier is required.", nameof(updateId));
        _ = await CallAsync("ConfirmUpdate", new[] { new UaVariant(UaBuiltInType.Guid, updateId) }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>所有上传入口先验证本地目标，明显无效的路径或操作不能在打开并写入远端文件后才拒绝。</summary>
    private static void ValidateTargets(ReadOnlyMemory<ConfigurationUpdateTargetType> targets)
    {
        if (targets.IsEmpty || targets.Length > 4096) throw new ArgumentOutOfRangeException(nameof(targets));
        foreach (var target in targets.Span)
            if (target == null || string.IsNullOrEmpty(target.Path) || target.Path.Length > 65536 || !Enum.IsDefined(target.UpdateType))
                throw new ArgumentException("A configuration target is invalid.", nameof(targets));
    }

    /// <summary>方法通过标准BrowsePath解析，支持同类型的非默认实例，不缓存可被模型替代的闭包身份。</summary>
    private async ValueTask<CallMethodResult> CallAsync(string name, UaVariant[] input, CancellationToken token)
    {
        var descriptor = UaConfigurationFileDeclarations.Layouts[^1].Methods.Single(method => method.Name == name);
        var method = await ResolveAsync(name, UaNodeIds.HasComponent, token).ConfigureAwait(false);
        var response = await _transport.CallAsync(new() { MethodsToCall = new[] { new CallMethodRequest { ObjectId = NodeId, MethodId = method, InputArguments = input } } }, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested(); if (response.ResponseHeader == null) throw InvalidResponse(); Good(response.ResponseHeader.ServiceResult);
        if (response.Results is not { Length: 1 } called || called[0] == null) throw InvalidResponse(); var result = called[0];
        if (result.StatusCode != UaStatusCodes.Uncertain || name != "CloseAndUpdate") Good(result.StatusCode);
        if (result.InputArgumentResults is { Length: > 0 } statuses && statuses.Length != input.Length
            || result.InputArgumentDiagnosticInfos is { Length: > 0 } diagnostics && diagnostics.Length != input.Length) throw InvalidResponse();
        if (result.InputArgumentResults != null) foreach (var status in result.InputArgumentResults) Good(status);
        if ((result.OutputArguments?.Length ?? 0) != descriptor.Outputs.Length) throw InvalidResponse(); return result;
    }
    /// <summary>属性与方法都要求唯一且本地完整路径，不接受远端服务器或部分解析结果。</summary>
    private async ValueTask<UaNodeId> ResolveAsync(string name, UaNodeId reference, CancellationToken token)
    {
        var paths = await _transport.TranslateBrowsePathsToNodeIdsAsync(new() { BrowsePaths = new[] { new BrowsePath { StartingNode = NodeId,
            RelativePath = new() { Elements = new[] { new RelativePathElement { ReferenceTypeId = reference, TargetName = new(0, name) } } } } } }, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested(); if (paths.ResponseHeader == null) throw InvalidResponse(); Good(paths.ResponseHeader.ServiceResult);
        if (paths.Results is not { Length: 1 } results || results[0] == null) throw InvalidResponse(); Good(results[0].StatusCode);
        if (results[0].Targets is not { Length: 1 } targets || targets[0] == null || targets[0].RemainingPathIndex != uint.MaxValue
            || targets[0].TargetId.ServerIndex != 0 || !string.IsNullOrEmpty(targets[0].TargetId.NamespaceUri) || targets[0].TargetId.NodeId.IsNull) throw InvalidResponse();
        return targets[0].TargetId.NodeId;
    }
    /// <summary>取消或坏响应后的关闭使用独立有界令牌，原异常不被清理错误覆盖。</summary>
    private async ValueTask CloseBestEffortAsync(uint handle)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await _files.CloseFileAsync(NodeId, handle, timeout.Token).ConfigureAwait(false); }
        catch (Exception error) when (error is UaException or IOException or OperationCanceledException or ObjectDisposedException) { }
    }
    /// <summary>普通服务和方法失败保留远端准确状态，不把坏响应当作空成功。</summary>
    private static void Good(uint status) { if ((status & UaStatusCodeMasks.Severity) != 0) throw new UaException(status, "The configuration file operation failed."); }
    /// <summary>不完整、矛盾或类型错误的输出不能被解释为配置已成功更新。</summary>
    private static UaException InvalidResponse() => new(UaStatusCodes.BadDecodingError, "The configuration file response violates its standard contract.");
}

/// <summary>完整更新结果，逐目标拒绝时保留Uncertain以及所有原顺序状态。</summary>
public readonly record struct UaConfigurationUpdateResult(uint StatusCode, uint[] TargetResults, uint NewVersion, Guid UpdateId);
