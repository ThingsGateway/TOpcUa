using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>借用已激活服务传输的Part18客户端，完整方法签名由源生成提供，不自动重放管理操作。</summary>
public sealed partial class UaUserManagementClient
{
    /// <summary>连接生命周期归宿主，响应始终经过标准形状与逐项状态检查。</summary>
    private readonly IUaServiceTransport _transport;

    /// <summary>构造不建立隐含会话，也不尝试创建管理员账户。</summary>
    public UaUserManagementClient(IUaServiceTransport transport) { ArgumentNullException.ThrowIfNull(transport); _transport = transport; }

    /// <summary>一次批读完整账户与策略，Users的SecurityAdmin和加密要求由远端严格执行。</summary>
    public async ValueTask<UaUserManagementConfiguration> ReadAsync(CancellationToken cancellationToken = default)
    {
        var values = await ReadFieldsAsync(true, cancellationToken).ConfigureAwait(false); var value = values[0] ?? throw InvalidResponse();
        if (value.Type != UaBuiltInType.ExtensionObject || !value.IsArray || value.Dimensions != null || value.Value is not (null or UaExtensionObject[])) throw InvalidResponse();
        var encoded = (UaExtensionObject[]?)value.Value ?? Array.Empty<UaExtensionObject>(); var users = new UserManagementDataType[encoded.Length];
        var names = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < users.Length; index++)
        {
            if (UaMessageEncoding.DecodeExtension(encoded[index]) is not UserManagementDataType user || string.IsNullOrWhiteSpace(user.UserName)
                || !names.Add(user.UserName)) throw InvalidResponse();
            users[index] = user;
        }
        return new(users, Policy(values));
    }

    /// <summary>普通及首次改密受限会话可单独读取公开密码策略，不隐含读取管理员Users属性。</summary>
    public async ValueTask<UaUserPasswordPolicy> ReadPasswordPolicyAsync(CancellationToken cancellationToken = default)
        => Policy(await ReadFieldsAsync(false, cancellationToken).ConfigureAwait(false));

    /// <summary>一次发送标准有序输入，检查完整服务、方法、参数结果以及无输出合同。</summary>
    private async ValueTask CallAsync(UaUserManagementMethod method, UaVariant[] inputs, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var response = await _transport.CallAsync(new() { MethodsToCall = new[] { new CallMethodRequest {
            ObjectId = UaUserManagementIds.InstanceId, MethodId = method.InstanceId, InputArguments = inputs } } }, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (response.ResponseHeader == null) throw InvalidResponse(); RequireGood(response.ResponseHeader.ServiceResult);
        if (response.Results is not { Length: 1 } results || results[0] == null) throw InvalidResponse(); var result = results[0]; RequireGood(result.StatusCode);
        if (result.InputArgumentResults is { Length: > 0 } statuses && statuses.Length != inputs.Length
            || result.InputArgumentDiagnosticInfos is { Length: > 0 } diagnostics && diagnostics.Length != inputs.Length
            || result.OutputArguments is { Length: > 0 }) throw InvalidResponse();
        if (result.InputArgumentResults != null) foreach (var status in result.InputArgumentResults) RequireGood(status);
    }

    /// <summary>按标准属性名解析完整本地路径，未知可选说明可缺省，重复目标及部分路径被拒绝。</summary>
    private async ValueTask<UaVariant?[]> ReadFieldsAsync(bool includeUsers, CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); var fields = UaUserManagementDeclarations.Fields; var first = includeUsers ? 0 : 1;
        var paths = new BrowsePath[fields.Length - first];
        for (var position = 0; position < paths.Length; position++) paths[position] = new() { StartingNode = UaUserManagementIds.InstanceId,
            RelativePath = new() { Elements = new[] { new RelativePathElement { ReferenceTypeId = UaNodeIds.HasProperty,
                TargetName = new(0, fields[first + position].Name) } } } };
        var translated = await _transport.TranslateBrowsePathsToNodeIdsAsync(new() { BrowsePaths = paths }, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested(); if (translated.ResponseHeader == null) throw InvalidResponse(); RequireGood(translated.ResponseHeader.ServiceResult);
        if (translated.Results == null || translated.Results.Length != paths.Length) throw InvalidResponse();
        var seen = new HashSet<UaNodeId>(); var requests = new List<ReadValueId>(); var indices = new List<int>();
        for (var position = 0; position < paths.Length; position++)
        {
            var item = translated.Results[position]; if (item == null) throw InvalidResponse();
            if (item.StatusCode == UaStatusCodes.BadNoMatch && fields[first + position].Optional) continue;
            RequireGood(item.StatusCode);
            if (item.Targets is not { Length: 1 } targets || targets[0] == null || targets[0].RemainingPathIndex != uint.MaxValue
                || targets[0].TargetId.ServerIndex != 0 || !string.IsNullOrEmpty(targets[0].TargetId.NamespaceUri)
                || targets[0].TargetId.NodeId.IsNull || !seen.Add(targets[0].TargetId.NodeId)) throw InvalidResponse();
            requests.Add(new() { NodeId = targets[0].TargetId.NodeId, AttributeId = UaAttributeIds.Value }); indices.Add(first + position);
        }
        var read = await _transport.ReadAsync(new() { NodesToRead = requests.ToArray(), TimestampsToReturn = TimestampsToReturn.Neither }, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested(); if (read.ResponseHeader == null) throw InvalidResponse(); RequireGood(read.ResponseHeader.ServiceResult);
        if (read.Results == null || read.Results.Length != requests.Count) throw InvalidResponse(); var values = new UaVariant?[fields.Length];
        for (var position = 0; position < indices.Count; position++)
        {
            RequireGood(read.Results[position].StatusCode);
            values[indices[position]] = read.Results[position].Value ?? throw InvalidResponse();
        }
        return values;
    }

    /// <summary>准确读取Range、UInt32掩码与可选LocalizedText，不将缺失必选值或错误结构当成默认策略。</summary>
    private static UaUserPasswordPolicy Policy(UaVariant?[] values)
    {
        var range = values[1] ?? throw InvalidResponse(); var options = values[2] ?? throw InvalidResponse(); var restrictions = values[3];
        if (range.Type != UaBuiltInType.ExtensionObject || range.IsArray || range.Dimensions != null || range.Value is not UaExtensionObject extension
            || UaMessageEncoding.DecodeExtension(extension) is not Protocol.Range length || !double.IsFinite(length.Low) || !double.IsFinite(length.High)
            || length.Low < 0 || length.High < length.Low || options.Type != UaBuiltInType.UInt32 || options.IsArray || options.Dimensions != null
            || options.Value is not uint flags) throw InvalidResponse();
        var text = default(UaLocalizedText);
        if (restrictions is { } present)
        {
            if (present.Type != UaBuiltInType.LocalizedText || present.IsArray || present.Dimensions != null || present.Value is not UaLocalizedText value) throw InvalidResponse();
            text = value;
        }
        return new(length.Low, length.High, (PasswordOptionsMask)flags, text);
    }
    /// <summary>逐项坏状态保留远端实际状态，成功细分类状态仍可正常读取。</summary>
    private static void RequireGood(uint status) { if ((status & UaStatusCodeMasks.Severity) != 0) throw new UaException(status, "The user management service failed."); }
    /// <summary>损坏响应拒绝本次操作，不用反射或宽松类型转换兜底。</summary>
    private static UaException InvalidResponse() => new(UaStatusCodes.BadDecodingError, "The user management response violates its standard contract.");
}
