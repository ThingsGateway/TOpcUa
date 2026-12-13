using System;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>借用已激活传输的Part12在线配置客户端，管理操作不隐式重连或自动重放。</summary>
public sealed partial class UaServerConfigurationClient
{
    /// <summary>会话生命周期由调用方拥有，方法和响应完整性在本入口逐次验证。</summary>
    private readonly IUaServiceTransport _transport;

    /// <summary>只绑定现有服务入口，不创建默认管理员或额外网络会话。</summary>
    public UaServerConfigurationClient(IUaServiceTransport transport)
    {
        ArgumentNullException.ThrowIfNull(transport);
        _transport = transport;
    }

    /// <summary>读取指定证书组的真实拒绝叶证书；空身份选择默认应用组，方法按标准浏览名解析且不自动重放。</summary>
    public async ValueTask<byte[][]> GetCertificateGroupRejectedListAsync(UaNodeId certificateGroupId = default, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var group = certificateGroupId.IsNull ? UaServerConfigurationIds.DefaultApplicationGroup : certificateGroupId;
        var translated = await _transport.TranslateBrowsePathsToNodeIdsAsync(new()
        {
            BrowsePaths = new[] { new BrowsePath { StartingNode = group,
            RelativePath = new() { Elements = new[] { new RelativePathElement { ReferenceTypeId = UaNodeIds.HasComponent, TargetName = new(0, "GetRejectedList") } } } } }
        },
            cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (translated.ResponseHeader == null) throw InvalidResponse(); RequireGood(translated.ResponseHeader.ServiceResult);
        if (translated.Results is not { Length: 1 } results || results[0] == null) throw InvalidResponse(); RequireGood(results[0].StatusCode);
        if (results[0].Targets is not { Length: 1 } targets || targets[0] == null || targets[0].RemainingPathIndex != uint.MaxValue
            || targets[0].TargetId.ServerIndex != 0 || !string.IsNullOrEmpty(targets[0].TargetId.NamespaceUri) || targets[0].TargetId.NodeId.IsNull)
            throw InvalidResponse();
        var output = await CallAsync(UaServerConfigurationDeclarations.RejectedListMethod, Array.Empty<UaVariant>(), cancellationToken,
            group, targets[0].TargetId.NodeId).ConfigureAwait(false);
        return (byte[][]?)output[0].Value ?? Array.Empty<byte[]>();
    }

    /// <summary>一次读取标准事务诊断六字段，按源生成类型、秩和结构编码验证，不把损坏正文当成成功空诊断。</summary>
    public async ValueTask<UaConfigurationTransactionDiagnostics> ReadTransactionDiagnosticsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested(); var fields = UaServerConfigurationDeclarations.Diagnostics[^1].Fields;
        var paths = new BrowsePath[fields.Length];
        for (var index = 0; index < fields.Length; index++)
            paths[index] = new()
            {
                StartingNode = UaServerConfigurationIds.InstanceId,
                RelativePath = new()
                {
                    Elements = new[] {
                new RelativePathElement { ReferenceTypeId = UaNodeIds.HasComponent, TargetName = new(0, "TransactionDiagnostics") },
                new RelativePathElement { ReferenceTypeId = UaNodeIds.HasProperty, TargetName = new(0, fields[index].Name) } }
                }
            };
        var translated = await _transport.TranslateBrowsePathsToNodeIdsAsync(new() { BrowsePaths = paths }, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (translated.ResponseHeader == null) throw InvalidResponse(); RequireGood(translated.ResponseHeader.ServiceResult);
        if (translated.Results?.Length != fields.Length) throw InvalidResponse();
        var requests = new ReadValueId[fields.Length];
        for (var index = 0; index < fields.Length; index++)
        {
            var result = translated.Results[index] ?? throw InvalidResponse(); RequireGood(result.StatusCode);
            if (result.Targets is not { Length: 1 } targets || targets[0] == null || targets[0].RemainingPathIndex != uint.MaxValue
                || targets[0].TargetId.ServerIndex != 0 || !string.IsNullOrEmpty(targets[0].TargetId.NamespaceUri) || targets[0].TargetId.NodeId.IsNull)
                throw InvalidResponse();
            for (var previous = 0; previous < index; previous++) if (requests[previous].NodeId == targets[0].TargetId.NodeId) throw InvalidResponse();
            requests[index] = new() { NodeId = targets[0].TargetId.NodeId, AttributeId = UaAttributeIds.Value };
        }
        var response = await _transport.ReadAsync(new() { NodesToRead = requests, TimestampsToReturn = TimestampsToReturn.Neither }, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (response.ResponseHeader == null) throw InvalidResponse(); RequireGood(response.ResponseHeader.ServiceResult);
        if (response.Results?.Length != fields.Length) throw InvalidResponse();
        if (response.Results[0].StatusCode == UaStatusCodes.BadOutOfService)
        {
            foreach (var result in response.Results) if (result.StatusCode != UaStatusCodes.BadOutOfService) throw InvalidResponse();
            return new(DateTime.MinValue, DateTime.MinValue, UaStatusCodes.Good, Array.Empty<UaNodeId>(), Array.Empty<UaNodeId>(), Array.Empty<TransactionErrorType>());
        }
        var active = response.Results[2].StatusCode == UaStatusCodes.BadInvalidState;
        var values = new UaVariant[fields.Length];
        for (var index = 0; index < fields.Length; index++)
        {
            if (index == 2 && active && response.Results[index].Value == null) { values[index] = UaVariant.FromStatusCode(UaStatusCodes.Good); continue; }
            if (index != 2 || !active) RequireGood(response.Results[index].StatusCode);
            if (response.Results[index].Value is not { } value || !Matches(value, fields[index].Argument)) throw InvalidResponse(); values[index] = value;
        }
        var encodedErrors = (UaExtensionObject[]?)values[5].Value ?? Array.Empty<UaExtensionObject>(); var errors = new TransactionErrorType[encodedErrors.Length];
        for (var index = 0; index < errors.Length; index++)
        {
            if (UaMessageEncoding.DecodeExtension(encodedErrors[index]) is not TransactionErrorType error || error.TargetId.IsNull) throw InvalidResponse();
            errors[index] = error;
        }
        if (active && values[1].GetDateTime() != DateTime.MinValue) throw InvalidResponse();
        return new(values[0].GetDateTime(), values[1].GetDateTime(), (uint)values[2].Value!,
            (UaNodeId[]?)values[3].Value ?? Array.Empty<UaNodeId>(), (UaNodeId[]?)values[4].Value ?? Array.Empty<UaNodeId>(), errors)
        { HasStarted = true, IsActive = active };
    }

    /// <summary>批量读取标准配置属性，使用浏览路径适配合法的实例属性身份。</summary>
    public async ValueTask<UaServerConfigurationCapabilities> ReadCapabilitiesAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var fields = UaServerConfigurationDeclarations.Fields;
        var paths = new BrowsePath[fields.Length];
        for (var index = 0; index < paths.Length; index++)
            paths[index] = new()
            {
                StartingNode = UaServerConfigurationIds.InstanceId,
                RelativePath = new()
                {
                    Elements = new[] {
                new RelativePathElement { ReferenceTypeId = UaNodeIds.HasProperty, TargetName = new(0, fields[index].Name) } }
                }
            };
        var translated = await _transport.TranslateBrowsePathsToNodeIdsAsync(new() { BrowsePaths = paths }, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (translated.ResponseHeader == null) throw InvalidResponse();
        RequireGood(translated.ResponseHeader.ServiceResult);
        if (translated.Results?.Length != paths.Length) throw InvalidResponse();
        var requests = new ReadValueId[fields.Length]; var selectedFields = new int[fields.Length]; var count = 0;
        for (var index = 0; index < fields.Length; index++)
        {
            var result = translated.Results[index] ?? throw InvalidResponse();
            if (result.StatusCode == UaStatusCodes.BadNoMatch && fields[index].Optional) continue;
            RequireGood(result.StatusCode);
            if (result.Targets is not { Length: 1 } targets || targets[0] == null || targets[0].RemainingPathIndex != uint.MaxValue
                || targets[0].TargetId.ServerIndex != 0 || !string.IsNullOrEmpty(targets[0].TargetId.NamespaceUri) || targets[0].TargetId.NodeId.IsNull)
                throw InvalidResponse();
            for (var earlier = 0; earlier < count; earlier++)
                if (requests[earlier].NodeId == targets[0].TargetId.NodeId) throw InvalidResponse();
            requests[count] = new() { NodeId = targets[0].TargetId.NodeId, AttributeId = UaAttributeIds.Value }; selectedFields[count++] = index;
        }
        if (count != requests.Length) Array.Resize(ref requests, count);
        var read = await _transport.ReadAsync(new() { NodesToRead = requests, TimestampsToReturn = TimestampsToReturn.Neither }, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (read.ResponseHeader == null) throw InvalidResponse();
        RequireGood(read.ResponseHeader.ServiceResult);
        if (read.Results?.Length != count) throw InvalidResponse();
        var values = new UaVariant[fields.Length];
        for (var index = 0; index < count; index++)
        {
            RequireGood(read.Results[index].StatusCode);
            if (read.Results[index].Value is not { } value || !Matches(value, fields[selectedFields[index]].Argument)) throw InvalidResponse();
            values[selectedFields[index]] = value;
        }
        return new((string[]?)values[0].Value ?? Array.Empty<string>(), (string[]?)values[1].Value ?? Array.Empty<string>(),
            values[2].Value is uint maximum ? maximum : 0, values[3].GetBoolean())
        {
            ApplicationUri = (string?)values[4].Value,
            ProductUri = (string?)values[5].Value,
            ApplicationType = values[6].Value is int applicationType ? (ApplicationType)applicationType : null,
            ApplicationNames = (UaLocalizedText[]?)values[7].Value ?? Array.Empty<UaLocalizedText>(),
            HasSecureElement = values[8].Value is bool secure ? secure : null,
            SupportsTransactions = values[9].Value is bool transactions ? transactions : null,
            InApplicationSetup = values[10].Value is bool setup ? setup : null
        };
    }

    /// <summary>发送一次标准Call，坏服务、逐参数错误或损坏输出均拒绝，不重放已可能提交的变更。</summary>
    private async ValueTask<UaVariant[]> CallAsync(UaServerConfigurationMethod method, UaVariant[] inputs, CancellationToken token, UaNodeId objectId = default, UaNodeId methodId = default)
    {
        token.ThrowIfCancellationRequested();
        var response = await _transport.CallAsync(new()
        {
            MethodsToCall = new[] { new CallMethodRequest {
            ObjectId = objectId.IsNull ? UaServerConfigurationIds.InstanceId : objectId,
            MethodId = methodId.IsNull ? method.InstanceId : methodId, InputArguments = inputs } }
        }, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (response.ResponseHeader == null) throw InvalidResponse(); RequireGood(response.ResponseHeader.ServiceResult);
        if (response.Results is not { Length: 1 } results || results[0] == null) throw InvalidResponse();
        var result = results[0]; RequireGood(result.StatusCode);
        if (!result.MatchesInputCount(inputs.Length))
            throw InvalidResponse();
        if (result.InputArgumentResults != null) foreach (var status in result.InputArgumentResults) RequireGood(status);
        var outputs = result.OutputArguments ?? Array.Empty<UaVariant>();
        if (outputs.Length != method.Outputs.Length) throw InvalidResponse();
        for (var index = 0; index < outputs.Length; index++)
            if (!Matches(outputs[index], method.Outputs[index])) throw InvalidResponse();
        if (method.Name is "CreateSigningRequest" or "CreateSelfSignedCertificate" && outputs[0].Value is not byte[] { Length: > 0 }) throw InvalidResponse();
        if (method.Name == "GetCertificates" && outputs[0].Value is UaNodeId[] types)
            foreach (var type in types) if (type.IsNull) throw InvalidResponse();
        if (method.Name is "GetCertificates" or "GetRejectedList" && outputs[^1].Value is byte[][] certificates)
            foreach (var certificate in certificates) if (certificate is not { Length: > 0 }) throw InvalidResponse();
        return outputs;
    }

    /// <summary>精确区分ByteString和ByteString数组，拒绝矩阵、装箱错型及空必选标量。</summary>
    private static bool Matches(UaVariant value, Argument argument)
    {
        if (value.Dimensions != null || value.IsArray != (argument.ValueRank == UaValueRanks.OneDimension)) return false;
        if (argument.DataType == UaNodeIds.ByteString)
            return value.Type == UaBuiltInType.ByteString && (value.IsArray ? value.Value is null or byte[][] : value.Value is byte[]);
        if (argument.DataType == UaNodeIds.NodeId)
            return value.Type == UaBuiltInType.NodeId && (value.IsArray ? value.Value is null or UaNodeId[] : value.Value is UaNodeId);
        if (argument.DataType == UaNodeIds.String || argument.DataType == new UaNodeId(UaDataTypeIds.UriString))
            return value.Type == UaBuiltInType.String && (value.IsArray ? value.Value is null or string[] : value.Value is null or string);
        if (argument.DataType == UaNodeIds.UInt32) return value.Type == UaBuiltInType.UInt32 && !value.IsArray && value.Value is uint;
        if (argument.DataType == UaNodeIds.UtcTime) return value.Type == UaBuiltInType.DateTime && !value.IsArray && value.Value is DateTime;
        if (argument.DataType == UaNodeIds.StatusCode) return value.Type == UaBuiltInType.StatusCode && !value.IsArray && value.Value is uint;
        if (argument.DataType == new UaNodeId(UaDataTypeIds.TransactionErrorType)) return value.Type == UaBuiltInType.ExtensionObject && value.IsArray && value.Value is null or UaExtensionObject[];
        if (argument.DataType == new UaNodeId(UaDataTypeIds.ApplicationType)) return value.Type == UaBuiltInType.Int32 && !value.IsArray && value.Value is int type && Enum.IsDefined((ApplicationType)type);
        if (argument.DataType == UaNodeIds.LocalizedText) return value.Type == UaBuiltInType.LocalizedText && value.IsArray && value.Value is null or UaLocalizedText[];
        return argument.DataType == UaNodeIds.Boolean && value.Type == UaBuiltInType.Boolean && !value.IsArray && value.Value is bool;
    }

    /// <summary>远端错误保留准确状态，允许协议定义的Good细分类成功状态。</summary>
    private static void RequireGood(uint status)
    {
        if ((status & UaStatusCodeMasks.Severity) != 0) throw new UaException(status, "The server configuration operation failed.");
    }
    /// <summary>损坏响应不能被当作空列表或成功更新继续使用。</summary>
    private static UaException InvalidResponse() => new(UaStatusCodes.BadDecodingError, "The server configuration response violates its standard contract.");
}
