using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>借用当前已建立会话的标准角色客户端，方法签名由源生成提供，不拥有连接或自动重放管理操作。</summary>
public sealed partial class UaRoleClient
{
    /// <summary>固定传输可为实际UaClient或宿主的服务边界，响应均执行完整合同校验。</summary>
    private readonly IUaServiceTransport _transport;

    /// <summary>构造不创建会话，不向远端发送隐含管理操作。</summary>
    public UaRoleClient(IUaServiceTransport transport) { ArgumentNullException.ThrowIfNull(transport); _transport = transport; }

    /// <summary>一次解析标准属性路径后批读，缺必选、坏秩和错误结构编码不能伪装成空配置。</summary>
    public async ValueTask<UaRoleConfiguration> ReadAsync(UaNodeId roleId, CancellationToken cancellationToken = default)
    {
        var identities = await ResolveFieldsAsync(roleId, cancellationToken).ConfigureAwait(false);
        var requests = new List<ReadValueId>(); var indices = new List<int>(); var fields = UaRoleDeclarations.Fields;
        for (var index = 0; index < fields.Length; index++)
        {
            if (identities[index].IsNull) continue;
            requests.Add(new() { NodeId = identities[index], AttributeId = UaAttributeIds.Value }); indices.Add(index);
        }
        var response = await _transport.ReadAsync(new() { NodesToRead = requests.ToArray(), TimestampsToReturn = TimestampsToReturn.Neither }, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (response.ResponseHeader == null) throw InvalidResponse(); RequireGood(response.ResponseHeader.ServiceResult);
        if (response.Results == null || response.Results.Length != requests.Count) throw InvalidResponse();
        var values = new UaVariant[fields.Length];
        for (var position = 0; position < indices.Count; position++)
        {
            RequireGood(response.Results[position].StatusCode);
            if (response.Results[position].Value is not { } value) throw InvalidResponse(); values[indices[position]] = value;
        }
        var configuration = new UaRoleConfiguration {
            Identities = Structures<IdentityMappingRuleType>(values[0]), ApplicationsExclude = identities[1].IsNull || Boolean(values[1]),
            Applications = identities[2].IsNull ? Array.Empty<string>() : Strings(values[2]), EndpointsExclude = identities[3].IsNull || Boolean(values[3]),
            Endpoints = identities[4].IsNull ? Array.Empty<EndpointType>() : Structures<EndpointType>(values[4]),
            CustomConfiguration = !identities[5].IsNull && Boolean(values[5]) };
        try { return new UaRoleSnapshot(configuration, new UaRoleOptions()).Copy(); }
        catch (UaException exception) { throw new UaException(UaStatusCodes.BadDecodingError, "The role configuration response is invalid.", exception); }
    }

    /// <summary>按标准属性写入应用包含/排除开关，服务及逐项失败保持准确状态。</summary>
    public ValueTask SetApplicationsExcludeAsync(UaNodeId roleId, bool exclude, CancellationToken cancellationToken = default)
        => WriteFlagAsync(roleId, "ApplicationsExclude", exclude, cancellationToken);
    /// <summary>按标准属性写入端点包含/排除开关，不改变其现有规则数组。</summary>
    public ValueTask SetEndpointsExcludeAsync(UaNodeId roleId, bool exclude, CancellationToken cancellationToken = default)
        => WriteFlagAsync(roleId, "EndpointsExclude", exclude, cancellationToken);

    /// <summary>每个变更只发送一次，准确检查方法及参数结果，空输出方法不能接受额外正文。</summary>
    private async ValueTask<UaVariant[]> CallAsync(UaNodeId owner, UaNodeId method, UaVariant[] inputs, int outputCount, CancellationToken token)
    {
        if (owner.IsNull) throw new ArgumentException("A role owner identifier is required.", nameof(owner));
        token.ThrowIfCancellationRequested();
        var response = await _transport.CallAsync(new() { MethodsToCall = new[] { new CallMethodRequest { ObjectId = owner, MethodId = method, InputArguments = inputs } } }, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (response.ResponseHeader == null) throw InvalidResponse(); RequireGood(response.ResponseHeader.ServiceResult);
        if (response.Results is not { Length: 1 } results || results[0] == null) throw InvalidResponse(); var result = results[0]; RequireGood(result.StatusCode);
        if (result.InputArgumentResults is { Length: > 0 } statuses && statuses.Length != inputs.Length
            || result.InputArgumentDiagnosticInfos is { Length: > 0 } diagnostics && diagnostics.Length != inputs.Length) throw InvalidResponse();
        if (result.InputArgumentResults != null) foreach (var status in result.InputArgumentResults) RequireGood(status);
        var outputs = result.OutputArguments ?? Array.Empty<UaVariant>(); if (outputs.Length != outputCount) throw InvalidResponse();
        return outputs;
    }

    /// <summary>同一批转换六条标准属性路径，每条路径必须完整到达唯一的本地节点，未知可选属性保持缺失。</summary>
    private async ValueTask<UaNodeId[]> ResolveFieldsAsync(UaNodeId roleId, CancellationToken token)
    {
        if (roleId.IsNull) throw new ArgumentException("A role identifier is required.", nameof(roleId)); token.ThrowIfCancellationRequested();
        var fields = UaRoleDeclarations.Fields; var paths = new BrowsePath[fields.Length];
        for (var index = 0; index < paths.Length; index++) paths[index] = new() { StartingNode = roleId, RelativePath = new() {
            Elements = new[] { new RelativePathElement { ReferenceTypeId = UaNodeIds.HasProperty, IncludeSubtypes = false, TargetName = new(0, fields[index].Name) } } } };
        var response = await _transport.TranslateBrowsePathsToNodeIdsAsync(new() { BrowsePaths = paths }, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (response.ResponseHeader == null) throw InvalidResponse(); RequireGood(response.ResponseHeader.ServiceResult);
        if (response.Results == null || response.Results.Length != paths.Length) throw InvalidResponse();
        var result = new UaNodeId[paths.Length]; var seen = new HashSet<UaNodeId>();
        for (var index = 0; index < result.Length; index++)
        {
            var item = response.Results[index]; if (item == null) throw InvalidResponse();
            if (item.StatusCode == UaStatusCodes.BadNoMatch && fields[index].Optional) continue;
            RequireGood(item.StatusCode);
            if (item.Targets is not { Length: 1 } targets || targets[0] == null || targets[0].RemainingPathIndex != uint.MaxValue
                || targets[0].TargetId.ServerIndex != 0 || !string.IsNullOrEmpty(targets[0].TargetId.NamespaceUri)
                || targets[0].TargetId.NodeId.IsNull || !seen.Add(targets[0].TargetId.NodeId)) throw InvalidResponse();
            result[index] = targets[0].TargetId.NodeId;
        }
        return result;
    }

    /// <summary>写入属性按当前图重新解析，不缓存可能已被替换的实例节点。</summary>
    private async ValueTask WriteFlagAsync(UaNodeId id, string field, bool value, CancellationToken token)
    {
        var ids = await ResolveFieldsAsync(id, token).ConfigureAwait(false); var position = -1;
        for (var index = 0; index < UaRoleDeclarations.Fields.Length; index++) if (UaRoleDeclarations.Fields[index].Name == field) { position = index; break; }
        if (position < 0 || ids[position].IsNull) throw new UaException(UaStatusCodes.BadNotSupported, "The server does not expose the requested role flag.");
        var response = await _transport.WriteAsync(new() { NodesToWrite = new[] { new WriteValue { NodeId = ids[position], AttributeId = UaAttributeIds.Value,
            Value = new(UaVariant.FromBoolean(value)) } } }, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (response.ResponseHeader == null) throw InvalidResponse(); RequireGood(response.ResponseHeader.ServiceResult);
        if (response.Results is not { Length: 1 } results) throw InvalidResponse(); RequireGood(results[0]);
    }

    /// <summary>结构数组必须保持精确一维ExtensionObject存储及真实标准编码，未知正文不能返回默认配置。</summary>
    private static T[] Structures<T>(UaVariant value) where T : class, IUaEncodable
    {
        if (value.Type != UaBuiltInType.ExtensionObject || !value.IsArray || value.Dimensions != null || value.Value is not (null or UaExtensionObject[])) throw InvalidResponse();
        var extensions = (UaExtensionObject[]?)value.Value ?? Array.Empty<UaExtensionObject>(); var result = new T[extensions.Length];
        for (var index = 0; index < result.Length; index++) result[index] = UaMessageEncoding.DecodeExtension(extensions[index]) as T ?? throw InvalidResponse();
        return result;
    }

    /// <summary>字符串数组只接受准确存储；后续完整规则验证拒绝null条目和非法URI。</summary>
    private static string[] Strings(UaVariant value)
    {
        if (value.Type != UaBuiltInType.String || !value.IsArray || value.Dimensions != null || value.Value is not (null or string[])) throw InvalidResponse();
        return ((string[]?)value.Value).AsSpan().ToArray();
    }
    /// <summary>布尔属性不将整数或文本作宽松真假转换。</summary>
    private static bool Boolean(UaVariant value)
    {
        if (value.Type != UaBuiltInType.Boolean || value.IsArray || value.Dimensions != null || value.Value is not bool result) throw InvalidResponse(); return result;
    }
    /// <summary>成功包络中的坏状态仍是远端实际失败，不转换为默认值。</summary>
    private static void RequireGood(uint status) { if ((status & UaStatusCodeMasks.Severity) != 0) throw new UaException(status, "The role management service failed."); }
    /// <summary>声明形状损坏独立于权限拒绝，不将反射或字符串作为后备读取路径。</summary>
    private static UaException InvalidResponse() => new(UaStatusCodes.BadDecodingError, "The role management response violates its standard contract.");
}
