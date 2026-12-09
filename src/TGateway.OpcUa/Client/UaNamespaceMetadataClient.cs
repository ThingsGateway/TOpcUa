using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// Part5元数据客户端借用已建立的服务传输，按真实URI识别对象，不依赖服务器的节点命名规则。
/// </summary>
public sealed class UaNamespaceMetadataClient
{
    /// <summary>普通查询及分页使用已有源生成服务，不建立隐藏Session或接管连接所有权。</summary>
    private readonly IUaServiceTransport _transport;
    /// <summary>目录查找的对象数量预算，恶意分页不能把单次查询变成无界枚举。</summary>
    private readonly int _maximumNamespaces;
    /// <summary>属性和对象分页共同限制最多64页，空页仍消费预算。</summary>
    private const int MaximumPages = 64;

    /// <summary>建立有界客户端，目录预算在发出首个请求前验证。</summary>
    public UaNamespaceMetadataClient(IUaServiceTransport transport, int maximumNamespaces = 1024)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumNamespaces, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maximumNamespaces, 65536);
        _transport = transport; _maximumNamespaces = maximumNamespaces;
    }

    /// <summary>按NamespaceUri属性精确匹配当前目录，找不到返回空NodeId，不按BrowseName猜测身份。</summary>
    public async ValueTask<UaNodeId> FindAsync(string namespaceUri, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(namespaceUri);
        if (namespaceUri.Length > UaNamespaceMetadataSnapshot.MaximumTextLength) throw new ArgumentOutOfRangeException(nameof(namespaceUri));
        var entries = await BrowseAsync(UaNodeIds.ServerNamespaces, UaNodeIds.HasComponent, NodeClass.Object,
            _maximumNamespaces, cancellationToken).ConfigureAwait(false);
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var metadata = await ReadAsync(Local(entry.NodeId), cancellationToken).ConfigureAwait(false);
            if (string.Equals(metadata.NamespaceUri, namespaceUri, StringComparison.Ordinal)) return Local(entry.NodeId);
        }
        return default;
    }

    /// <summary>浏览必选和可选属性后一次批读，严格核对数量、身份、逐项状态和源生成的字段形状。</summary>
    public async ValueTask<UaNamespaceMetadata> ReadAsync(UaNodeId metadataId, CancellationToken cancellationToken = default)
    {
        if (metadataId.IsNull) throw new ArgumentException("A namespace metadata identifier is required.", nameof(metadataId));
        var properties = await BrowseAsync(metadataId, UaNodeIds.HasProperty, NodeClass.Variable, 64, cancellationToken).ConfigureAwait(false);
        var fields = UaNamespaceMetadataLayout.Fields;
        var present = new bool[fields.Length]; var values = new UaVariant[fields.Length];
        var requests = new List<ReadValueId>(fields.Length); var indices = new List<int>(fields.Length);
        var identities = new HashSet<UaNodeId>();
        foreach (var property in properties)
        {
            if (property.BrowseName.NamespaceIndex != 0) continue;
            for (var index = 0; index < fields.Length; index++)
            {
                if (!string.Equals(fields[index].Name, property.BrowseName.Name, StringComparison.Ordinal)) continue;
                if (present[index] || !identities.Add(Local(property.NodeId))) throw InvalidResponse();
                present[index] = true; indices.Add(index);
                requests.Add(new ReadValueId { NodeId = Local(property.NodeId), AttributeId = UaAttributeIds.Value });
                break;
            }
        }
        for (var index = 0; index < fields.Length; index++) if (!present[index] && !fields[index].Optional) throw InvalidResponse();
        cancellationToken.ThrowIfCancellationRequested();
        var response = await _transport.ReadAsync(new ReadRequest { NodesToRead = requests.ToArray(), TimestampsToReturn = TimestampsToReturn.Neither }, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (response.ResponseHeader == null) throw InvalidResponse();
        RequireGood(response.ResponseHeader.ServiceResult);
        if (response.Results == null || response.Results.Length != requests.Count) throw InvalidResponse();
        for (var index = 0; index < response.Results.Length; index++)
        {
            RequireGood(response.Results[index].StatusCode);
            if (response.Results[index].Value is not { } value) throw InvalidResponse();
            values[indices[index]] = value;
        }
        try
        {
            return new UaNamespaceMetadataSnapshot(UaNamespaceMetadataLayout.Decode(values, present)).Capture();
        }
        catch (ArgumentException exception) { throw new UaException(UaStatusCodes.BadDecodingError, "The namespace metadata contains invalid field values.", exception); }
        catch (UaException exception) when (exception.StatusCode != UaStatusCodes.BadDecodingError)
        { throw new UaException(UaStatusCodes.BadDecodingError, "The namespace metadata contains invalid permission declarations.", exception); }
    }

    /// <summary>解析可选标准NamespaceFile组件，缺失返回空标识，重复或远程组件不能伪装为可用本地文件。</summary>
    public async ValueTask<UaNodeId> GetNamespaceFileAsync(UaNodeId metadataId, CancellationToken cancellationToken = default)
    {
        if (metadataId.IsNull) throw new ArgumentException("A namespace metadata identifier is required.", nameof(metadataId));
        var components = await BrowseAsync(metadataId, UaNodeIds.HasComponent, NodeClass.Object, 64, cancellationToken).ConfigureAwait(false);
        var result = default(UaNodeId);
        foreach (var component in components)
        {
            if (component.BrowseName != new UaQualifiedName(0, "NamespaceFile")) continue;
            if (!result.IsNull) throw InvalidResponse();
            result = Local(component.NodeId);
        }
        return result;
    }

    /// <summary>调用标准无输入无输出ExportNamespace，文件读取继续使用现有UaFileSystemClient及真实会话句柄。</summary>
    public async ValueTask ExportNamespaceAsync(UaNodeId fileId, CancellationToken cancellationToken = default)
    {
        if (fileId.IsNull) throw new ArgumentException("A namespace file identifier is required.", nameof(fileId));
        cancellationToken.ThrowIfCancellationRequested();
        var response = await _transport.CallAsync(new CallRequest { MethodsToCall = new[] { new CallMethodRequest {
            ObjectId = fileId, MethodId = UaNodeIds.AddressSpaceFileTypeExportNamespace, InputArguments = System.Array.Empty<UaVariant>() } } }, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (response.ResponseHeader == null) throw InvalidResponse(); RequireGood(response.ResponseHeader.ServiceResult);
        if (response.Results is not { Length: 1 } || response.Results[0] == null) throw InvalidResponse();
        var result = response.Results[0]; RequireGood(result.StatusCode);
        if (result.OutputArguments is { Length: > 0 } || result.InputArgumentResults is { Length: > 0 }
            || result.InputArgumentDiagnosticInfos is { Length: > 0 }) throw InvalidResponse();
    }

    /// <summary>属性与目录共用有界真实分页，失败和取消时用独立收尾令牌归还仍持有的续点。</summary>
    [SuppressMessage("Roslynator", "RCS1075:Avoid empty catch clause that catches System.Exception", Justification = "归还服务器续点属于补偿清理，失败不能覆盖分页的原始结果或异常。")]
    private async ValueTask<List<ReferenceDescription>> BrowseAsync(UaNodeId owner, UaNodeId referenceType, NodeClass nodeClass,
        int maximum, CancellationToken cancellationToken)
    {
        byte[]? continuation = null;
        var result = new List<ReferenceDescription>();
        try
        {
            for (var page = 0; ; page++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (page == MaximumPages) throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The namespace metadata browse page limit was exceeded.");
                BrowseResult[]? responses; ResponseHeader? header;
                if (continuation == null)
                {
                    var response = await _transport.BrowseAsync(new BrowseRequest { NodesToBrowse = new[] { new BrowseDescription {
                        NodeId = owner, BrowseDirection = BrowseDirection.Forward, ReferenceTypeId = referenceType, IncludeSubtypes = true,
                        NodeClassMask = (uint)nodeClass, ResultMask = UaBrowseResultMasks.All } } }, cancellationToken).ConfigureAwait(false);
                    responses = response.Results; header = response.ResponseHeader;
                }
                else
                {
                    var response = await _transport.BrowseNextAsync(new BrowseNextRequest { ContinuationPoints = new[] { continuation } }, cancellationToken).ConfigureAwait(false);
                    responses = response.Results; header = response.ResponseHeader;
                }
                if (responses is { Length: 1 } && responses[0] != null)
                    continuation = responses[0].ContinuationPoint is { Length: > 0 } received ? received : null;
                if (header == null || responses is not { Length: 1 } || responses[0] == null) throw InvalidResponse();
                var current = responses[0];
                continuation = current.ContinuationPoint is { Length: > 0 } token ? token : null;
                cancellationToken.ThrowIfCancellationRequested();
                RequireGood(header.ServiceResult); RequireGood(current.StatusCode);
                if (current.References is { } references)
                {
                    if (references.Length > maximum - result.Count)
                        throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The namespace metadata browse result limit was exceeded.");
                    foreach (var reference in references)
                    {
                        if (reference == null || !reference.IsForward || reference.NodeClass != nodeClass) throw InvalidResponse();
                        _ = Local(reference.NodeId); result.Add(reference);
                    }
                }
                if (continuation == null) return result;
            }
        }
        finally
        {
            if (continuation != null)
            {
                try { await _transport.BrowseNextAsync(new BrowseNextRequest { ReleaseContinuationPoints = true, ContinuationPoints = new[] { continuation } }, CancellationToken.None).ConfigureAwait(false); }
                catch (Exception) { }
            }
        }
    }

    /// <summary>元数据属性必须是本服务器的实际节点，不能把远程ExpandedNodeId误作本地编号读写。</summary>
    private static UaNodeId Local(UaExpandedNodeId value)
    {
        if (value.NodeId.IsNull || value.ServerIndex != 0 || value.NamespaceUri != null) throw InvalidResponse();
        return value.NodeId;
    }

    /// <summary>标量必须同时匹配线类型、秩及CLR存储，不做有损数字或字符串强制转换。</summary>
    internal static T Scalar<T>(UaVariant value, UaBuiltInType type)
    {
        if (value.Type != type || value.IsArray || value.Dimensions != null || value.Value is not T result) throw InvalidResponse();
        return result;
    }

    /// <summary>标准null数组表示空数组，实际数组必须是一维且存储元素准确，响应返回独占副本。</summary>
    internal static T[] Array<T>(UaVariant value, UaBuiltInType type)
    {
        if (value.Type != type || !value.IsArray || value.Dimensions != null || value.Value is not (null or T[])) throw InvalidResponse();
        return ((T[]?)value.Value).AsSpan().ToArray();
    }

    /// <summary>IdType在线上按Int32数组表达，未知枚举在完整快照验证时拒绝。</summary>
    internal static IdType[] Kinds(UaVariant value) => System.Array.ConvertAll(Array<int>(value, UaBuiltInType.Int32), static item => (IdType)item);

    /// <summary>权限逐项要求准确结构编码，不能把未知扩展正文默认为空权限。</summary>
    internal static RolePermissionType[] Roles(UaVariant value)
    {
        var extensions = Array<UaExtensionObject>(value, UaBuiltInType.ExtensionObject);
        if (extensions.Length > UaRolePermissions.MaximumRoles) throw InvalidResponse();
        var result = new RolePermissionType[extensions.Length];
        for (var index = 0; index < result.Length; index++)
            result[index] = UaMessageEncoding.DecodeExtension(extensions[index]) as RolePermissionType ?? throw InvalidResponse();
        return result;
    }

    /// <summary>服务和逐项失败保留远端状态，成功包络不能覆盖损坏的字段正文。</summary>
    private static void RequireGood(uint status)
    {
        if ((status & UaStatusCodeMasks.Severity) != 0) throw new UaException(status, "The namespace metadata service failed.");
    }
    /// <summary>协议形状错误独立于业务拒绝，不降级为反射或宽松默认读取。</summary>
    private static UaException InvalidResponse() => new(UaStatusCodes.BadDecodingError, "The namespace metadata response does not match its declared contract.");
}
