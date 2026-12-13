using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace TOpcUa.InteropReference;

/// <summary>官方Client直接提交四种节点管理服务，独立核对新Server的创建、引用方向、注册和删除副作用。</summary>
internal sealed class OfficialNodeManagementVerification
{
    /// <summary>二万个 Int32 强制双向多块传输，同时不超过官方默认数组元素配额。</summary>
    private const int ChunkedArrayLength = 20000;

    /// <summary>单次服务有五秒请求期限，场景还受调用方统一取消预算约束。</summary>
    private const uint ServiceTimeoutMilliseconds = 5000;
    /// <summary>所有请求均从已经认证并验证信任的真实官方通道发送。</summary>
    private readonly ITransportChannel _channel;
    /// <summary>动态节点操作与后继读取始终属于同一已激活Session。</summary>
    private readonly NodeId _token;
    /// <summary>统一取消只结束本场景持有的请求，不修改服务器生命周期。</summary>
    private readonly CancellationToken _cancellationToken;
    /// <summary>每个真实服务请求均使用独立递增关联句柄。</summary>
    private uint _handle;

    /// <summary>只借用官方公开传输与认证身份，不通过新驱动协议类型进行进程内适配。</summary>
    private OfficialNodeManagementVerification(ITransportChannel channel, NodeId token, CancellationToken cancellationToken)
    {
        _channel = channel; _token = token; _cancellationToken = cancellationToken;
    }

    /// <summary>原业务节点用于证明失败与删除之后会话仍然可用且未改变无关值。</summary>
    internal static Task VerifyAsync(ITransportChannel channel, NodeId token, NodeId setpoint, CancellationToken cancellationToken)
        => new OfficialNodeManagementVerification(channel, token, cancellationToken).RunAsync(setpoint);

    /// <summary>混合结果有精确位置，所有完成证据均在真实写后读取、引用浏览与删除后读取之后输出。</summary>
    private async Task RunAsync(NodeId setpoint)
    {
        var folder = new NodeId("Interop.Managed.Folder", setpoint.NamespaceIndex);
        var peer = new NodeId("Interop.Managed.Peer", setpoint.NamespaceIndex);
        var variable = new NodeId("Interop.Managed.Value", setpoint.NamespaceIndex);
        var unknown = new NodeId("Interop.Managed.Unknown", setpoint.NamespaceIndex);
        var created = await SendAsync<AddNodesResponse>(new AddNodesRequest
        {
            NodesToAdd = new[] {
            Object(folder, ObjectIds.ObjectsFolder), Object(unknown, unknown), Object(peer, ObjectIds.ObjectsFolder),
            new AddNodesItem { ParentNodeId = folder, ReferenceTypeId = ReferenceTypeIds.HasComponent, RequestedNewNodeId = variable,
                BrowseName = new QualifiedName("ManagedValue", variable.NamespaceIndex), NodeClass = NodeClass.Variable,
                TypeDefinition = VariableTypeIds.BaseDataVariableType, NodeAttributes = new ExtensionObject(new VariableAttributes {
                    SpecifiedAttributes = (uint)(NodeAttributesMask.DisplayName | NodeAttributesMask.Description | NodeAttributesMask.Value
                        | NodeAttributesMask.DataType | NodeAttributesMask.ValueRank | NodeAttributesMask.AccessLevel | NodeAttributesMask.UserAccessLevel),
                    DisplayName = new LocalizedText("en", "Managed value"), Description = new LocalizedText("en", "Wire-created Int32"),
                    DataType = DataTypeIds.Int32, ValueRank = ValueRanks.Scalar, Value = Variant.From(7),
                    AccessLevel = AccessLevels.CurrentReadOrWrite, UserAccessLevel = AccessLevels.CurrentReadOrWrite }) } }
        });
        if (created.Results.Count != 4) throw new InvalidOperationException("The independent AddNodes result count is incorrect.");
        Statuses(new ArrayOf<StatusCode>(created.Results.Memory.ToArray().Select(item => item.StatusCode).ToArray()),
            StatusCodes.Good, StatusCodes.BadParentNodeIdInvalid, StatusCodes.Good, StatusCodes.Good);
        if (!created.Results.Memory.ToArray().Select(item => item.AddedNodeId).SequenceEqual(new[] { folder, NodeId.Null, peer, variable }))
            throw new InvalidOperationException("The independent AddNodes returned incorrect successful or rejected identities.");
        await RequireAttributesAsync(variable);
        var written = await SendAsync<WriteResponse>(new WriteRequest
        {
            NodesToWrite = new[] {
            new WriteValue { NodeId = variable, AttributeId = Attributes.Value, Value = new DataValue(Variant.From("incorrect type")) },
            new WriteValue { NodeId = variable, AttributeId = Attributes.Value, Value = new DataValue(Variant.From(42)) } }
        });
        Statuses(written.Results, StatusCodes.BadTypeMismatch, StatusCodes.Good);
        await RequireValueAsync(variable, 42);
        var references = await SendAsync<AddReferencesResponse>(new AddReferencesRequest
        {
            ReferencesToAdd = new[] {
            Reference(peer, variable), Reference(peer, variable), Reference(unknown, variable) }
        });
        Statuses(references.Results, StatusCodes.Good, StatusCodes.BadDuplicateReferenceNotAllowed, StatusCodes.BadSourceNodeIdInvalid);
        await RequireReferencesAsync(peer, variable, true, true);
        var removed = await SendAsync<DeleteReferencesResponse>(new DeleteReferencesRequest
        {
            ReferencesToDelete = new[] {
            Deletion(peer, variable, true, false), Deletion(unknown, variable, true, false) }
        });
        Statuses(removed.Results, StatusCodes.Good, StatusCodes.BadSourceNodeIdInvalid);
        await RequireReferencesAsync(peer, variable, false, true);
        removed = await SendAsync<DeleteReferencesResponse>(new DeleteReferencesRequest
        {
            ReferencesToDelete = new[] {
            Deletion(variable, peer, false, false) }
        });
        Statuses(removed.Results, StatusCodes.Good);
        await RequireReferencesAsync(peer, variable, false, false);
        references = await SendAsync<AddReferencesResponse>(new AddReferencesRequest { ReferencesToAdd = new[] { Reference(peer, variable) } });
        Statuses(references.Results, StatusCodes.Good);
        removed = await SendAsync<DeleteReferencesResponse>(new DeleteReferencesRequest
        {
            ReferencesToDelete = new[] {
            Deletion(peer, variable, true, true) }
        });
        Statuses(removed.Results, StatusCodes.Good);
        await RequireReferencesAsync(peer, variable, false, false);
        var registered = await SendAsync<RegisterNodesResponse>(new RegisterNodesRequest { NodesToRegister = new[] { folder, variable, variable } });
        var aliases = registered.RegisteredNodeIds;
        if (aliases.Count != 3 || aliases.Memory.ToArray().Any(item => item.IsNull) || aliases[1] != aliases[2])
            throw new InvalidOperationException("The independent RegisterNodes lost duplicate identities or returned an empty identity.");
        var registeredRead = await SendAsync<ReadResponse>(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = aliases.Memory.ToArray().Select(alias => new ReadValueId { NodeId = alias, AttributeId = Attributes.NodeId }).ToArray()
        });
        if (registeredRead.Results.Count != 3) throw new InvalidOperationException("The independent registered-node read result count is incorrect.");
        var originalIds = new[] { folder, variable, variable };
        for (var index = 0; index < originalIds.Length; index++)
            if (registeredRead.Results[index].StatusCode != StatusCodes.Good
                || !registeredRead.Results[index].WrappedValue.Equals(Variant.From(originalIds[index])))
                throw new InvalidOperationException("The independent registered identity resolved to a different managed node.");
        await RequireValueAsync(aliases[1], 42);
        await SendAsync<UnregisterNodesResponse>(new UnregisterNodesRequest { NodesToUnregister = aliases });
        await RequireValueAsync(variable, 42);
        await VerifyChunkedArrayAsync(folder, variable);
        var deleted = await SendAsync<DeleteNodesResponse>(new DeleteNodesRequest
        {
            NodesToDelete = new[] {
            new DeleteNodesItem { NodeId = variable, DeleteTargetReferences = true },
            new DeleteNodesItem { NodeId = unknown, DeleteTargetReferences = true },
            new DeleteNodesItem { NodeId = folder, DeleteTargetReferences = true },
            new DeleteNodesItem { NodeId = peer, DeleteTargetReferences = true } }
        });
        Statuses(deleted.Results, StatusCodes.Good, StatusCodes.BadNodeIdUnknown, StatusCodes.Good, StatusCodes.Good);
        var read = await SendAsync<ReadResponse>(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] {
            new ReadValueId { NodeId = variable, AttributeId = Attributes.Value },
            new ReadValueId { NodeId = folder, AttributeId = Attributes.NodeClass },
            new ReadValueId { NodeId = peer, AttributeId = Attributes.NodeClass },
            new ReadValueId { NodeId = setpoint, AttributeId = Attributes.Value } }
        });
        Statuses(new ArrayOf<StatusCode>(read.Results.Memory.ToArray().Select(item => item.StatusCode).ToArray()), StatusCodes.BadNodeIdUnknown,
            StatusCodes.BadNodeIdUnknown, StatusCodes.BadNodeIdUnknown, StatusCodes.Good);
        if (!read.Results[3].WrappedValue.Equals(Variant.From(44.5)))
            throw new InvalidOperationException("The independent node deletion changed the original business value.");
        var parents = await SendAsync<BrowseResponse>(new BrowseRequest
        {
            NodesToBrowse = new[] { new BrowseDescription {
            NodeId = ObjectIds.ObjectsFolder, ReferenceTypeId = ReferenceTypeIds.Organizes, BrowseDirection = BrowseDirection.Forward,
            ResultMask = (uint)BrowseResultMask.All } }
        });
        if (parents.Results.Count != 1 || parents.Results[0].StatusCode != StatusCodes.Good || !parents.Results[0].ContinuationPoint.IsEmpty
            || parents.Results[0].References.Memory.ToArray().Any(item => item.NodeId == new ExpandedNodeId(folder) || item.NodeId == new ExpandedNodeId(peer)))
            throw new InvalidOperationException("The independent node deletion retained a parent reference.");
        Console.WriteLine("NodeManagementVerification: official client; partial creation, exact attributes, writes, directed references, registration and deletion passed.");
    }

    /// <summary>独立官方编解码处理超过单块的数组创建、更新和读取，并保持首次结果在后续消息之后仍然正确。</summary>
    private async Task VerifyChunkedArrayAsync(NodeId folder, NodeId sibling)
    {
        var node = new NodeId("Interop.Managed.ChunkedArray", folder.NamespaceIndex);
        var values = new int[ChunkedArrayLength];
        for (var index = 0; index < values.Length; index++) values[index] = index * 31;
        var created = await SendAsync<AddNodesResponse>(new AddNodesRequest
        {
            NodesToAdd = new[] { new AddNodesItem {
            ParentNodeId = folder, ReferenceTypeId = ReferenceTypeIds.HasComponent, RequestedNewNodeId = node,
            BrowseName = new QualifiedName("ChunkedArray", node.NamespaceIndex), NodeClass = NodeClass.Variable,
            TypeDefinition = VariableTypeIds.BaseDataVariableType, NodeAttributes = new ExtensionObject(new VariableAttributes {
                SpecifiedAttributes = (uint)(NodeAttributesMask.DisplayName | NodeAttributesMask.Value | NodeAttributesMask.DataType
                    | NodeAttributesMask.ValueRank | NodeAttributesMask.AccessLevel | NodeAttributesMask.UserAccessLevel),
                DisplayName = new LocalizedText("en", "Chunked array"), DataType = DataTypeIds.Int32, ValueRank = ValueRanks.OneDimension,
                Value = Variant.From(new ArrayOf<int>(values)), AccessLevel = AccessLevels.CurrentReadOrWrite,
                UserAccessLevel = AccessLevels.CurrentReadOrWrite }) } }
        });
        if (created.Results.Count != 1 || created.Results[0].StatusCode != StatusCodes.Good || created.Results[0].AddedNodeId != node)
            throw new InvalidOperationException("The independent server did not create the multi-chunk array node.");
        var snapshot = default(ArrayOf<int>);
        for (var round = 0; round < 2; round++)
        {
            if (round != 0)
            {
                for (var index = 0; index < values.Length; index++) values[index] = -values[index] - 1;
                var written = await SendAsync<WriteResponse>(new WriteRequest
                {
                    NodesToWrite = new[] { new WriteValue {
                    NodeId = node, AttributeId = Attributes.Value, Value = new DataValue(Variant.From(new ArrayOf<int>(values))) } }
                });
                Statuses(written.Results, StatusCodes.Good);
            }
            var read = await SendAsync<ReadResponse>(new ReadRequest
            {
                TimestampsToReturn = TimestampsToReturn.Neither,
                NodesToRead = new[] { new ReadValueId { NodeId = node, AttributeId = Attributes.Value } }
            });
            if (read.Results.Count != 1 || read.Results[0].StatusCode != StatusCodes.Good)
                throw new InvalidOperationException("The independent server rejected the multi-chunk array read.");
            var actual = read.Results[0].WrappedValue.GetInt32Array();
            if (!actual.Span.SequenceEqual(values))
                throw new InvalidOperationException("The independent multi-chunk response changed array values, order or length.");
            if (round == 0) snapshot = actual;
        }
        for (var index = 0; index < snapshot.Count; index++)
            if (snapshot[index] != index * 31)
                throw new InvalidOperationException("A later multi-chunk response overwrote the retained official array snapshot.");
        await VerifyBrowsePagesAsync(folder, sibling, node);
        var deleted = await SendAsync<DeleteNodesResponse>(new DeleteNodesRequest
        {
            NodesToDelete = new[] {
            new DeleteNodesItem { NodeId = node, DeleteTargetReferences = true } }
        });
        Statuses(deleted.Results, StatusCodes.Good);
        var missing = await SendAsync<ReadResponse>(new ReadRequest
        {
            NodesToRead = new[] {
            new ReadValueId { NodeId = node, AttributeId = Attributes.Value } }
        });
        if (missing.Results.Count != 1 || missing.Results[0].StatusCode != StatusCodes.BadNodeIdUnknown)
            throw new InvalidOperationException("The deleted multi-chunk array node remains readable.");
        Console.WriteLine("ChunkedArrayVerification: official client; 20000 Int32 values, create, write, two exact reads, retained snapshot and deletion passed.");
    }

    /// <summary>官方编码器验证完整页与两次单项分页的目标集合，并检查已消费和主动释放的续点都不能复用。</summary>
    private async Task VerifyBrowsePagesAsync(NodeId folder, NodeId sibling, NodeId arrayNode)
    {
        var description = new BrowseDescription
        {
            NodeId = folder,
            ReferenceTypeId = ReferenceTypeIds.HasComponent,
            BrowseDirection = BrowseDirection.Forward,
            ResultMask = (uint)BrowseResultMask.All
        };
        var expected = new[] { new ExpandedNodeId(sibling), new ExpandedNodeId(arrayNode) };
        var full = await SendAsync<BrowseResponse>(new BrowseRequest { NodesToBrowse = new[] { description } });
        if (full.Results.Count != 1 || full.Results[0].StatusCode != StatusCodes.Good || !full.Results[0].ContinuationPoint.IsEmpty
            || full.Results[0].References.Count != expected.Length
            || !full.Results[0].References.Memory.ToArray().Select(item => item.NodeId).ToHashSet().SetEquals(expected))
            throw new InvalidOperationException("The independent server returned an incorrect complete browse page.");
        var first = await SendAsync<BrowseResponse>(new BrowseRequest
        {
            RequestedMaxReferencesPerNode = 1,
            NodesToBrowse = new[] { description }
        });
        if (first.Results.Count != 1 || first.Results[0].StatusCode != StatusCodes.Good
            || first.Results[0].References.Count != 1 || first.Results[0].ContinuationPoint.IsEmpty)
            throw new InvalidOperationException("The independent server did not return the first single-reference page.");
        var firstTarget = first.Results[0].References[0].NodeId;
        var token = first.Results[0].ContinuationPoint;
        var second = await SendAsync<BrowseNextResponse>(new BrowseNextRequest { ContinuationPoints = new[] { token } });
        if (second.Results.Count != 1 || second.Results[0].StatusCode != StatusCodes.Good
            || second.Results[0].References.Count != 1 || !second.Results[0].ContinuationPoint.IsEmpty)
            throw new InvalidOperationException("The independent server did not finish the single-reference browse pages.");
        var references = new[] { first.Results[0].References[0], second.Results[0].References[0] };
        if (!references.Select(item => item.NodeId).ToHashSet().SetEquals(expected))
            throw new InvalidOperationException("The independent browse continuation duplicated or omitted a target.");
        foreach (var reference in references)
            if (!reference.IsForward || reference.ReferenceTypeId != ReferenceTypeIds.HasComponent || reference.NodeClass != NodeClass.Variable
                || reference.TypeDefinition != new ExpandedNodeId(VariableTypeIds.BaseDataVariableType)
                || reference.BrowseName != new QualifiedName(reference.NodeId == new ExpandedNodeId(sibling) ? "ManagedValue" : "ChunkedArray", folder.NamespaceIndex))
                throw new InvalidOperationException("The independent browse page changed reference metadata.");
        var consumed = await SendAsync<BrowseNextResponse>(new BrowseNextRequest { ContinuationPoints = new[] { token } });
        if (consumed.Results.Count != 1 || consumed.Results[0].StatusCode != StatusCodes.BadContinuationPointInvalid
            || consumed.Results[0].References.Count != 0)
            throw new InvalidOperationException("The independent server accepted a consumed browse continuation.");
        var releasable = await SendAsync<BrowseResponse>(new BrowseRequest
        {
            RequestedMaxReferencesPerNode = 1,
            NodesToBrowse = new[] { description }
        });
        if (releasable.Results.Count != 1 || releasable.Results[0].StatusCode != StatusCodes.Good || releasable.Results[0].ContinuationPoint.IsEmpty)
            throw new InvalidOperationException("The independent server did not allocate a releasable browse continuation.");
        token = releasable.Results[0].ContinuationPoint;
        var released = await SendAsync<BrowseNextResponse>(new BrowseNextRequest { ReleaseContinuationPoints = true, ContinuationPoints = new[] { token } });
        if (released.Results.Count != 1 || released.Results[0].StatusCode != StatusCodes.Good
            || released.Results[0].References.Count != 0 || !released.Results[0].ContinuationPoint.IsEmpty)
            throw new InvalidOperationException("The independent server did not release the browse continuation.");
        consumed = await SendAsync<BrowseNextResponse>(new BrowseNextRequest { ContinuationPoints = new[] { token } });
        if (consumed.Results.Count != 1 || consumed.Results[0].StatusCode != StatusCodes.BadContinuationPointInvalid)
            throw new InvalidOperationException("The independent server accepted a released browse continuation.");
        if (first.Results[0].References[0].NodeId != firstTarget)
            throw new InvalidOperationException("A later browse response overwrote the retained first page.");
        Console.WriteLine("BrowsePageVerification: official client; complete page, single-reference pages, exact targets, metadata, consumed and released continuations passed.");
    }

    /// <summary>对象固定使用BaseObjectType，父节点不存在时不得返回成功身份或留下部分注册。</summary>
    private static AddNodesItem Object(NodeId node, NodeId parent) => new()
    {
        ParentNodeId = parent,
        RequestedNewNodeId = node,
        ReferenceTypeId = ReferenceTypeIds.Organizes,
        BrowseName = new QualifiedName(node.ToString(), node.NamespaceIndex),
        NodeClass = NodeClass.Object,
        TypeDefinition = ObjectTypeIds.BaseObjectType,
        NodeAttributes = new ExtensionObject(new ObjectAttributes
        {
            SpecifiedAttributes = (uint)NodeAttributesMask.DisplayName,
            DisplayName = new LocalizedText("en", node.ToString())
        })
    };

    /// <summary>额外Organizes关系不与变量原有HasComponent父关系混淆。</summary>
    private static AddReferencesItem Reference(NodeId source, NodeId target) => new()
    {
        SourceNodeId = source,
        ReferenceTypeId = ReferenceTypeIds.Organizes,
        IsForward = true,
        TargetNodeId = target,
        TargetNodeClass = NodeClass.Variable
    };

    /// <summary>方向和双向删除标记分别控制线上两侧关系的生命周期。</summary>
    private static DeleteReferencesItem Deletion(NodeId source, NodeId target, bool forward, bool bidirectional) => new()
    {
        SourceNodeId = source,
        ReferenceTypeId = ReferenceTypeIds.Organizes,
        IsForward = forward,
        TargetNodeId = target,
        DeleteBidirectional = bidirectional
    };

    /// <summary>标准属性逐项比较Variant类型及值，扩展体漏字段或错误默认值不能被创建Good掩盖。</summary>
    private async Task RequireAttributesAsync(NodeId node)
    {
        var attributes = new[] { Attributes.NodeClass, Attributes.BrowseName, Attributes.DisplayName, Attributes.Description,
            Attributes.DataType, Attributes.ValueRank, Attributes.AccessLevel, Attributes.UserAccessLevel, Attributes.Value };
        var read = await SendAsync<ReadResponse>(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = attributes.Select(attribute => new ReadValueId { NodeId = node, AttributeId = attribute }).ToArray()
        });
        if (read.Results.Count != attributes.Length || read.Results.Memory.ToArray().Any(item => item.StatusCode != StatusCodes.Good))
            throw new InvalidOperationException("The independent created node did not expose every requested attribute.");
        var expected = new[] { Variant.From((int)NodeClass.Variable), Variant.From(new QualifiedName("ManagedValue", node.NamespaceIndex)),
            Variant.From(new LocalizedText("en", "Managed value")), Variant.From(new LocalizedText("en", "Wire-created Int32")),
            Variant.From(DataTypeIds.Int32), Variant.From(ValueRanks.Scalar), Variant.From(AccessLevels.CurrentReadOrWrite),
            Variant.From(AccessLevels.CurrentReadOrWrite), Variant.From(7) };
        for (var index = 0; index < expected.Length; index++)
            if (!read.Results[index].WrappedValue.Equals(expected[index]))
                throw new InvalidOperationException($"The independent created node attribute {attributes[index]} did not preserve its exact value and type.");
    }

    /// <summary>注册别名与原始标识均必须读到真实提交后的Int32，拒绝类型错误与默认零值。</summary>
    private async Task RequireValueAsync(NodeId node, int expected)
    {
        var read = await SendAsync<ReadResponse>(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { new ReadValueId { NodeId = node, AttributeId = Attributes.Value } }
        });
        if (read.Results.Count != 1 || read.Results[0].StatusCode != StatusCodes.Good || !read.Results[0].WrappedValue.Equals(Variant.From(expected)))
            throw new InvalidOperationException("The independent managed variable lost its exact Int32 value.");
    }

    /// <summary>双侧浏览检查完整数量与准确目标、方向、类别，单向删除不得偷偷同时清除另一侧。</summary>
    private async Task RequireReferencesAsync(NodeId source, NodeId target, bool forward, bool inverse)
    {
        var response = await SendAsync<BrowseResponse>(new BrowseRequest
        {
            NodesToBrowse = new[] {
            new BrowseDescription { NodeId = source, ReferenceTypeId = ReferenceTypeIds.Organizes, BrowseDirection = BrowseDirection.Forward,
                ResultMask = (uint)BrowseResultMask.All },
            new BrowseDescription { NodeId = target, ReferenceTypeId = ReferenceTypeIds.Organizes, BrowseDirection = BrowseDirection.Inverse,
                ResultMask = (uint)BrowseResultMask.All } }
        });
        if (response.Results.Count != 2) throw new InvalidOperationException("The independent reference browse result count is incorrect.");
        for (var index = 0; index < response.Results.Count; index++)
        {
            var result = response.Results[index];
            var expected = index == 0 ? forward : inverse;
            if (result.StatusCode != StatusCodes.Good || !result.ContinuationPoint.IsEmpty || result.References.Count != (expected ? 1 : 0))
                throw new InvalidOperationException("The independent reference mutation did not preserve the exact directed relationship count.");
            if (expected && (result.References[0].NodeId != new ExpandedNodeId(index == 0 ? target : source)
                || result.References[0].IsForward != (index == 0) || result.References[0].ReferenceTypeId != ReferenceTypeIds.Organizes
                || result.References[0].NodeClass != (index == 0 ? NodeClass.Variable : NodeClass.Object)))
                throw new InvalidOperationException("The independent reference mutation changed target identity, direction or node class.");
        }
    }

    /// <summary>逐项错误必须保持原请求位置，空结果或多余结果均不能以服务级成功代替。</summary>
    private static void Statuses(ArrayOf<StatusCode> actual, params StatusCode[] expected)
    {
        if (!actual.Span.SequenceEqual(expected))
            throw new InvalidOperationException($"The independent node management returned incorrect ordered per-item statuses: {string.Join(',', actual.Memory.ToArray())}.");
    }

    /// <summary>请求头携带真实认证、时间及关联句柄，响应必须同时通过服务级结果与具体类型检查。</summary>
    private async Task<T> SendAsync<T>(IServiceRequest request) where T : class, IServiceResponse
    {
        request.RequestHeader = new RequestHeader
        {
            AuthenticationToken = _token,
            RequestHandle = ++_handle,
            Timestamp = DateTimeUtc.Now,
            TimeoutHint = ServiceTimeoutMilliseconds
        };
        var response = await _channel.SendRequestAsync(request, _cancellationToken);
        if (response.ResponseHeader.ServiceResult != StatusCodes.Good) throw new ServiceResultException(response.ResponseHeader.ServiceResult);
        return response as T ?? throw new InvalidOperationException("The independent node management returned an unexpected response type.");
    }
}
