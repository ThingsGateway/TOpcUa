using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.InteropIndependent;

/// <summary>新Client通过官方Server真实节点管理服务核对部分失败、属性、引用方向和删除后的会话可用性。</summary>
internal static class NodeManagementVerification
{
    /// <summary>二万个 Int32 的八万字节正文超过协商分块上限，同时处于官方默认数组配额内。</summary>
    private const int ChunkedArrayLength = 20000;

    /// <summary>创建、写入、引用和注册均使用公开服务，任何成功标记必须等待全部后继状态核对完成。</summary>
    internal static async Task VerifyAsync(UaClient client, ushort namespaceIndex, UaNodeId setpoint, CancellationToken cancellationToken)
    {
        var folder = new UaNodeId("Interop.Managed.Folder", namespaceIndex);
        var peer = new UaNodeId("Interop.Managed.Peer", namespaceIndex);
        var variable = new UaNodeId("Interop.Managed.Value", namespaceIndex);
        var unknown = new UaNodeId("Interop.Managed.Unknown", namespaceIndex);
        var created = await client.AddNodesAsync(new()
        {
            NodesToAdd = new[] {
            Object(folder, UaNodeIds.ObjectsFolder), Object(unknown, unknown), Object(peer, UaNodeIds.ObjectsFolder),
            new AddNodesItem { ParentNodeId = new UaExpandedNodeId(folder), ReferenceTypeId = UaNodeIds.HasComponent,
                RequestedNewNodeId = new UaExpandedNodeId(variable), BrowseName = new UaQualifiedName(namespaceIndex, "ManagedValue"),
                NodeClass = NodeClass.Variable, TypeDefinition = new UaExpandedNodeId(UaNodeIds.BaseDataVariableType),
                NodeAttributes = UaMessageEncoding.EncodeExtension(new VariableAttributes {
                    SpecifiedAttributes = (uint)(NodeAttributesMask.DisplayName | NodeAttributesMask.Description | NodeAttributesMask.Value
                        | NodeAttributesMask.DataType | NodeAttributesMask.ValueRank | NodeAttributesMask.AccessLevel | NodeAttributesMask.UserAccessLevel),
                    DisplayName = new UaLocalizedText("Managed value", "en"), Description = new UaLocalizedText("Wire-created Int32", "en"),
                    DataType = UaNodeIds.Int32, ValueRank = UaValueRanks.Scalar, Value = UaVariant.FromInt32(7),
                    AccessLevel = (byte)(AccessLevelType.CurrentRead | AccessLevelType.CurrentWrite),
                    UserAccessLevel = (byte)(AccessLevelType.CurrentRead | AccessLevelType.CurrentWrite) }) } }
        }, cancellationToken);
        Good(created.ResponseHeader.ServiceResult);
        if (created.Results is not { Length: 4 }) throw new InvalidOperationException("The official AddNodes result count is incorrect.");
        Statuses(created.Results.Select(item => item.StatusCode).ToArray(), UaStatusCodes.Good, UaStatusCodes.BadParentNodeIdInvalid,
            UaStatusCodes.Good, UaStatusCodes.Good);
        if (!created.Results.Select(item => item.AddedNodeId).SequenceEqual(new[] { folder, default(UaNodeId), peer, variable }))
            throw new InvalidOperationException("The official AddNodes returned incorrect successful or rejected identities.");
        await RequireAttributesAsync(client, variable, cancellationToken);
        var written = await client.WriteAsync(new()
        {
            NodesToWrite = new[] {
            new WriteValue { NodeId = variable, AttributeId = UaAttributeIds.Value,
                Value = new UaDataValue(new UaVariant(UaBuiltInType.String, "incorrect type")) },
            new WriteValue { NodeId = variable, AttributeId = UaAttributeIds.Value, Value = new UaDataValue(UaVariant.FromInt32(42)) } }
        }, cancellationToken);
        Good(written.ResponseHeader.ServiceResult);
        Statuses(written.Results, UaStatusCodes.BadTypeMismatch, UaStatusCodes.Good);
        await RequireValueAsync(client, variable, 42, cancellationToken);
        var references = await client.AddReferencesAsync(new()
        {
            ReferencesToAdd = new[] {
            Reference(peer, variable), Reference(peer, variable), Reference(unknown, variable) }
        }, cancellationToken);
        Good(references.ResponseHeader.ServiceResult);
        Statuses(references.Results, UaStatusCodes.Good, UaStatusCodes.BadDuplicateReferenceNotAllowed, UaStatusCodes.BadSourceNodeIdInvalid);
        await RequireReferencesAsync(client, peer, variable, true, true, cancellationToken);
        var removed = await client.DeleteReferencesAsync(new()
        {
            ReferencesToDelete = new[] {
            Deletion(peer, variable, true, false), Deletion(unknown, variable, true, false) }
        }, cancellationToken);
        Good(removed.ResponseHeader.ServiceResult);
        Statuses(removed.Results, UaStatusCodes.Good, UaStatusCodes.BadSourceNodeIdInvalid);
        await RequireReferencesAsync(client, peer, variable, false, true, cancellationToken);
        removed = await client.DeleteReferencesAsync(new() { ReferencesToDelete = new[] { Deletion(variable, peer, false, false) } }, cancellationToken);
        Good(removed.ResponseHeader.ServiceResult);
        Statuses(removed.Results, UaStatusCodes.Good);
        await RequireReferencesAsync(client, peer, variable, false, false, cancellationToken);
        references = await client.AddReferencesAsync(new() { ReferencesToAdd = new[] { Reference(peer, variable) } }, cancellationToken);
        Good(references.ResponseHeader.ServiceResult);
        Statuses(references.Results, UaStatusCodes.Good);
        removed = await client.DeleteReferencesAsync(new() { ReferencesToDelete = new[] { Deletion(peer, variable, true, true) } }, cancellationToken);
        Good(removed.ResponseHeader.ServiceResult);
        Statuses(removed.Results, UaStatusCodes.Good);
        await RequireReferencesAsync(client, peer, variable, false, false, cancellationToken);
        var registered = await client.RegisterNodesAsync(new() { NodesToRegister = new[] { folder, variable, variable } }, cancellationToken);
        Good(registered.ResponseHeader.ServiceResult);
        if (registered.RegisteredNodeIds is not { Length: 3 } aliases || aliases.Any(item => item.IsNull) || aliases[1] != aliases[2])
            throw new InvalidOperationException("The official RegisterNodes lost duplicate identities or returned an empty identity.");
        var registeredRead = await client.ReadAsync(new()
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = aliases.Select(alias => new ReadValueId { NodeId = alias, AttributeId = UaAttributeIds.NodeId }).ToArray()
        }, cancellationToken);
        Good(registeredRead.ResponseHeader.ServiceResult);
        Statuses(registeredRead.Results?.Select(item => item.StatusCode).ToArray(), UaStatusCodes.Good, UaStatusCodes.Good, UaStatusCodes.Good);
        var originalIds = new[] { folder, variable, variable };
        for (var index = 0; index < originalIds.Length; index++)
            if (registeredRead.Results![index].Value is not { Type: UaBuiltInType.NodeId, IsArray: false } identity
                || identity.Value is not UaNodeId original || original != originalIds[index])
                throw new InvalidOperationException("The official registered identity resolved to a different managed node.");
        await RequireValueAsync(client, aliases[1], 42, cancellationToken);
        var unregistered = await client.UnregisterNodesAsync(new() { NodesToUnregister = aliases }, cancellationToken);
        Good(unregistered.ResponseHeader.ServiceResult);
        await RequireValueAsync(client, variable, 42, cancellationToken);
        await VerifyChunkedArrayAsync(client, folder, variable, cancellationToken);
        var deleted = await client.DeleteNodesAsync(new()
        {
            NodesToDelete = new[] {
            new DeleteNodesItem { NodeId = variable, DeleteTargetReferences = true },
            new DeleteNodesItem { NodeId = unknown, DeleteTargetReferences = true },
            new DeleteNodesItem { NodeId = folder, DeleteTargetReferences = true },
            new DeleteNodesItem { NodeId = peer, DeleteTargetReferences = true } }
        }, cancellationToken);
        Good(deleted.ResponseHeader.ServiceResult);
        Statuses(deleted.Results, UaStatusCodes.Good, UaStatusCodes.BadNodeIdUnknown, UaStatusCodes.Good, UaStatusCodes.Good);
        var read = await client.ReadAsync(new()
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] {
            new ReadValueId { NodeId = variable, AttributeId = UaAttributeIds.Value },
            new ReadValueId { NodeId = folder, AttributeId = UaAttributeIds.NodeClass },
            new ReadValueId { NodeId = peer, AttributeId = UaAttributeIds.NodeClass },
            new ReadValueId { NodeId = setpoint, AttributeId = UaAttributeIds.Value } }
        }, cancellationToken);
        Good(read.ResponseHeader.ServiceResult);
        Statuses(read.Results?.Select(item => item.StatusCode).ToArray(), UaStatusCodes.BadNodeIdUnknown, UaStatusCodes.BadNodeIdUnknown,
            UaStatusCodes.BadNodeIdUnknown, UaStatusCodes.Good);
        if (read.Results![3].Value is not { Type: UaBuiltInType.Double, IsArray: false } value || value.Value is not double actual || actual != 44.5)
            throw new InvalidOperationException("The official node deletion changed the original business value.");
        var parents = await client.BrowseAsync(new()
        {
            NodesToBrowse = new[] { new BrowseDescription {
            NodeId = UaNodeIds.ObjectsFolder, ReferenceTypeId = UaNodeIds.Organizes, BrowseDirection = BrowseDirection.Forward,
            ResultMask = UaBrowseResultMasks.All } }
        }, cancellationToken);
        Good(parents.ResponseHeader.ServiceResult);
        if (parents.Results is not { Length: 1 } || parents.Results[0].StatusCode != UaStatusCodes.Good
            || parents.Results[0].ContinuationPoint is { Length: > 0 }
            || parents.Results[0].References?.Any(item => item.NodeId.NodeId == folder || item.NodeId.NodeId == peer) == true)
            throw new InvalidOperationException("The official node deletion retained a parent reference.");
        Console.WriteLine("NodeManagementVerification: independent client; partial creation, exact attributes, writes, directed references, registration and deletion passed.");
    }

    /// <summary>通过真实 AddNodes、Write 和 Read 强制双向多块消息，逐元素核对后删除节点并再次确认身份不存在。</summary>
    private static async Task VerifyChunkedArrayAsync(UaClient client, UaNodeId folder, UaNodeId sibling, CancellationToken cancellationToken)
    {
        var node = new UaNodeId("Interop.Managed.ChunkedArray", folder.NamespaceIndex);
        var values = new int[ChunkedArrayLength];
        for (var index = 0; index < values.Length; index++) values[index] = index * 31;
        var created = await client.AddNodesAsync(new()
        {
            NodesToAdd = new[] { new AddNodesItem {
            ParentNodeId = new UaExpandedNodeId(folder), ReferenceTypeId = UaNodeIds.HasComponent,
            RequestedNewNodeId = new UaExpandedNodeId(node), BrowseName = new UaQualifiedName(node.NamespaceIndex, "ChunkedArray"),
            NodeClass = NodeClass.Variable, TypeDefinition = new UaExpandedNodeId(UaNodeIds.BaseDataVariableType),
            NodeAttributes = UaMessageEncoding.EncodeExtension(new VariableAttributes {
                SpecifiedAttributes = (uint)(NodeAttributesMask.DisplayName | NodeAttributesMask.Value | NodeAttributesMask.DataType
                    | NodeAttributesMask.ValueRank | NodeAttributesMask.AccessLevel | NodeAttributesMask.UserAccessLevel),
                DisplayName = new UaLocalizedText("Chunked array", "en"), DataType = UaNodeIds.Int32, ValueRank = UaValueRanks.OneDimension,
                Value = new UaVariant(UaBuiltInType.Int32, values, true),
                AccessLevel = (byte)(AccessLevelType.CurrentRead | AccessLevelType.CurrentWrite),
                UserAccessLevel = (byte)(AccessLevelType.CurrentRead | AccessLevelType.CurrentWrite) }) } }
        }, cancellationToken);
        Good(created.ResponseHeader.ServiceResult);
        if (created.Results is not { Length: 1 } || created.Results[0].StatusCode != UaStatusCodes.Good || created.Results[0].AddedNodeId != node)
            throw new InvalidOperationException("The official server did not create the multi-chunk array node.");
        int[]? snapshot = null;
        for (var round = 0; round < 2; round++)
        {
            if (round != 0)
            {
                for (var index = 0; index < values.Length; index++) values[index] = -values[index] - 1;
                var written = await client.WriteAsync(new()
                {
                    NodesToWrite = new[] { new WriteValue { NodeId = node,
                    AttributeId = UaAttributeIds.Value, Value = new UaDataValue(new UaVariant(UaBuiltInType.Int32, values, true)) } }
                }, cancellationToken);
                Good(written.ResponseHeader.ServiceResult);
                Statuses(written.Results, UaStatusCodes.Good);
            }
            var read = await client.ReadAsync(new()
            {
                TimestampsToReturn = TimestampsToReturn.Neither,
                NodesToRead = new[] { new ReadValueId { NodeId = node, AttributeId = UaAttributeIds.Value } }
            }, cancellationToken);
            Good(read.ResponseHeader.ServiceResult);
            if (read.Results is not { Length: 1 } || read.Results[0].StatusCode != UaStatusCodes.Good
                || read.Results[0].Value is not { Type: UaBuiltInType.Int32, IsArray: true, Value: int[] actual }
                || !actual.AsSpan().SequenceEqual(values))
                throw new InvalidOperationException("The official multi-chunk response changed array values, order or length.");
            snapshot ??= actual;
        }
        for (var index = 0; index < snapshot!.Length; index++)
            if (snapshot[index] != index * 31)
                throw new InvalidOperationException("A later multi-chunk response overwrote the retained array snapshot.");
        await VerifyBrowsePagesAsync(client, folder, sibling, node, cancellationToken);
        var deleted = await client.DeleteNodesAsync(new()
        {
            NodesToDelete = new[] {
            new DeleteNodesItem { NodeId = node, DeleteTargetReferences = true } }
        }, cancellationToken);
        Good(deleted.ResponseHeader.ServiceResult);
        Statuses(deleted.Results, UaStatusCodes.Good);
        var missing = await client.ReadAsync(new()
        {
            NodesToRead = new[] {
            new ReadValueId { NodeId = node, AttributeId = UaAttributeIds.Value } }
        }, cancellationToken);
        Good(missing.ResponseHeader.ServiceResult);
        Statuses(missing.Results?.Select(item => item.StatusCode).ToArray(), UaStatusCodes.BadNodeIdUnknown);
        Console.WriteLine("ChunkedArrayVerification: independent client; 20000 Int32 values, create, write, two exact reads, retained snapshot and deletion passed.");
    }

    /// <summary>通过新客户端验证官方完整页、单项续点和主动释放，按目标集合核对而不假定不同服务器的引用排序。</summary>
    private static async Task VerifyBrowsePagesAsync(UaClient client, UaNodeId folder, UaNodeId sibling, UaNodeId arrayNode,
        CancellationToken cancellationToken)
    {
        var description = new BrowseDescription
        {
            NodeId = folder,
            ReferenceTypeId = UaNodeIds.HasComponent,
            BrowseDirection = BrowseDirection.Forward,
            ResultMask = UaBrowseResultMasks.All
        };
        var expected = new[] { new UaExpandedNodeId(sibling), new UaExpandedNodeId(arrayNode) };
        var full = await client.BrowseAsync(new() { NodesToBrowse = new[] { description } }, cancellationToken);
        Good(full.ResponseHeader.ServiceResult);
        if (full.Results is not { Length: 1 } || full.Results[0].StatusCode != UaStatusCodes.Good
            || full.Results[0].ContinuationPoint is { Length: > 0 } || full.Results[0].References is not { Length: 2 } complete
            || !complete.Select(item => item.NodeId).ToHashSet().SetEquals(expected))
            throw new InvalidOperationException("The official server returned an incorrect complete browse page.");
        var first = await client.BrowseAsync(new()
        {
            RequestedMaxReferencesPerNode = 1,
            NodesToBrowse = new[] { description }
        }, cancellationToken);
        Good(first.ResponseHeader.ServiceResult);
        if (first.Results is not { Length: 1 } || first.Results[0].StatusCode != UaStatusCodes.Good
            || first.Results[0].References is not { Length: 1 } firstPage || first.Results[0].ContinuationPoint is not { Length: > 0 } token)
            throw new InvalidOperationException("The official server did not return the first single-reference page.");
        var firstTarget = firstPage[0].NodeId;
        var second = await client.BrowseNextAsync(new() { ContinuationPoints = new[] { token } }, cancellationToken);
        Good(second.ResponseHeader.ServiceResult);
        if (second.Results is not { Length: 1 } || second.Results[0].StatusCode != UaStatusCodes.Good
            || second.Results[0].References is not { Length: 1 } secondPage || second.Results[0].ContinuationPoint is { Length: > 0 })
            throw new InvalidOperationException("The official server did not finish the single-reference browse pages.");
        var references = new[] { firstPage[0], secondPage[0] };
        if (!references.Select(item => item.NodeId).ToHashSet().SetEquals(expected))
            throw new InvalidOperationException("The official browse continuation duplicated or omitted a target.");
        foreach (var reference in references)
            if (!reference.IsForward || reference.ReferenceTypeId != UaNodeIds.HasComponent || reference.NodeClass != NodeClass.Variable
                || reference.TypeDefinition != new UaExpandedNodeId(UaNodeIds.BaseDataVariableType)
                || reference.BrowseName != new UaQualifiedName(folder.NamespaceIndex,
                    reference.NodeId == new UaExpandedNodeId(sibling) ? "ManagedValue" : "ChunkedArray"))
                throw new InvalidOperationException("The official browse page changed reference metadata.");
        var consumed = await client.BrowseNextAsync(new() { ContinuationPoints = new[] { token } }, cancellationToken);
        Good(consumed.ResponseHeader.ServiceResult);
        if (consumed.Results is not { Length: 1 } || consumed.Results[0].StatusCode != UaStatusCodes.BadContinuationPointInvalid
            || consumed.Results[0].References is { Length: > 0 })
            throw new InvalidOperationException("The official server accepted a consumed browse continuation.");
        var releasable = await client.BrowseAsync(new()
        {
            RequestedMaxReferencesPerNode = 1,
            NodesToBrowse = new[] { description }
        }, cancellationToken);
        Good(releasable.ResponseHeader.ServiceResult);
        if (releasable.Results is not { Length: 1 } || releasable.Results[0].StatusCode != UaStatusCodes.Good
            || releasable.Results[0].ContinuationPoint is not { Length: > 0 } releaseToken)
            throw new InvalidOperationException("The official server did not allocate a releasable browse continuation.");
        var released = await client.BrowseNextAsync(new()
        {
            ReleaseContinuationPoints = true,
            ContinuationPoints = new[] { releaseToken }
        }, cancellationToken);
        Good(released.ResponseHeader.ServiceResult);
        if (released.Results is not { Length: 1 } || released.Results[0].StatusCode != UaStatusCodes.Good
            || released.Results[0].References is { Length: > 0 } || released.Results[0].ContinuationPoint is { Length: > 0 })
            throw new InvalidOperationException("The official server did not release the browse continuation.");
        consumed = await client.BrowseNextAsync(new() { ContinuationPoints = new[] { releaseToken } }, cancellationToken);
        Good(consumed.ResponseHeader.ServiceResult);
        if (consumed.Results is not { Length: 1 } || consumed.Results[0].StatusCode != UaStatusCodes.BadContinuationPointInvalid)
            throw new InvalidOperationException("The official server accepted a released browse continuation.");
        if (firstPage[0].NodeId != firstTarget)
            throw new InvalidOperationException("A later browse response overwrote the retained first page.");
        Console.WriteLine("BrowsePageVerification: independent client; complete page, single-reference pages, exact targets, metadata, consumed and released continuations passed.");
    }

    /// <summary>对象使用明确类型定义和唯一业务名称，未知父节点的失败不能留下被请求的身份。</summary>
    private static AddNodesItem Object(UaNodeId node, UaNodeId parent) => new()
    {
        ParentNodeId = new UaExpandedNodeId(parent),
        RequestedNewNodeId = new UaExpandedNodeId(node),
        ReferenceTypeId = UaNodeIds.Organizes,
        BrowseName = new UaQualifiedName(node.NamespaceIndex, node.ToString()),
        NodeClass = NodeClass.Object,
        TypeDefinition = new UaExpandedNodeId(UaNodeIds.BaseObjectType),
        NodeAttributes = UaMessageEncoding.EncodeExtension(new ObjectAttributes
        {
            SpecifiedAttributes = (uint)NodeAttributesMask.DisplayName,
            DisplayName = new UaLocalizedText(node.ToString(), "en")
        })
    };

    /// <summary>引用显式声明本地目标与变量类别，重复提交必须得到独立拒绝结果。</summary>
    private static AddReferencesItem Reference(UaNodeId source, UaNodeId target) => new()
    {
        SourceNodeId = source,
        ReferenceTypeId = UaNodeIds.Organizes,
        IsForward = true,
        TargetNodeId = new UaExpandedNodeId(target),
        TargetNodeClass = NodeClass.Variable
    };

    /// <summary>分别控制源侧方向与是否同步删除目标的反向关系。</summary>
    private static DeleteReferencesItem Deletion(UaNodeId source, UaNodeId target, bool forward, bool bidirectional) => new()
    {
        SourceNodeId = source,
        ReferenceTypeId = UaNodeIds.Organizes,
        IsForward = forward,
        TargetNodeId = new UaExpandedNodeId(target),
        DeleteBidirectional = bidirectional
    };

    /// <summary>九项线上属性核对类型及内容，避免只验证AddNodes状态而遗漏扩展体解码。</summary>
    private static async Task RequireAttributesAsync(UaClient client, UaNodeId node, CancellationToken cancellationToken)
    {
        var attributes = new[] { UaAttributeIds.NodeClass, UaAttributeIds.BrowseName, UaAttributeIds.DisplayName, UaAttributeIds.Description,
            UaAttributeIds.DataType, UaAttributeIds.ValueRank, UaAttributeIds.AccessLevel, UaAttributeIds.UserAccessLevel, UaAttributeIds.Value };
        var read = await client.ReadAsync(new()
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = attributes.Select(attribute => new ReadValueId { NodeId = node, AttributeId = attribute }).ToArray()
        }, cancellationToken);
        Good(read.ResponseHeader.ServiceResult);
        if (read.Results?.Length != attributes.Length || read.Results.Any(item => item.StatusCode != UaStatusCodes.Good))
            throw new InvalidOperationException("The official created node did not expose every requested attribute.");
        var expected = new object[] { (int)NodeClass.Variable, new UaQualifiedName(node.NamespaceIndex, "ManagedValue"),
            new UaLocalizedText("Managed value", "en"), new UaLocalizedText("Wire-created Int32", "en"), UaNodeIds.Int32,
            UaValueRanks.Scalar, (byte)(AccessLevelType.CurrentRead | AccessLevelType.CurrentWrite),
            (byte)(AccessLevelType.CurrentRead | AccessLevelType.CurrentWrite), 7 };
        for (var index = 0; index < expected.Length; index++)
            if (read.Results[index].Value is not { IsArray: false } value || !Equals(value.Value, expected[index]))
                throw new InvalidOperationException($"The official created node attribute {attributes[index]} did not preserve its exact value and type.");
    }

    /// <summary>注册返回身份和原始身份都必须读到实际提交的Int32，不接受默认值或错误类型。</summary>
    private static async Task RequireValueAsync(UaClient client, UaNodeId node, int expected, CancellationToken cancellationToken)
    {
        var read = await client.ReadAsync(new()
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { new ReadValueId { NodeId = node, AttributeId = UaAttributeIds.Value } }
        }, cancellationToken);
        Good(read.ResponseHeader.ServiceResult);
        if (read.Results is not { Length: 1 } || read.Results[0].StatusCode != UaStatusCodes.Good
            || read.Results[0].Value is not { Type: UaBuiltInType.Int32, IsArray: false } value || value.Value is not int actual || actual != expected)
            throw new InvalidOperationException("The official managed variable lost its exact Int32 value.");
    }

    /// <summary>两侧均按Organizes精确浏览，单向删除必须保留另一侧，双向删除必须清空两侧。</summary>
    private static async Task RequireReferencesAsync(UaClient client, UaNodeId source, UaNodeId target, bool forward, bool inverse,
        CancellationToken cancellationToken)
    {
        var response = await client.BrowseAsync(new()
        {
            NodesToBrowse = new[] {
            new BrowseDescription { NodeId = source, ReferenceTypeId = UaNodeIds.Organizes, BrowseDirection = BrowseDirection.Forward,
                ResultMask = UaBrowseResultMasks.All },
            new BrowseDescription { NodeId = target, ReferenceTypeId = UaNodeIds.Organizes, BrowseDirection = BrowseDirection.Inverse,
                ResultMask = UaBrowseResultMasks.All } }
        }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        if (response.Results is not { Length: 2 }) throw new InvalidOperationException("The official reference browse result count is incorrect.");
        for (var index = 0; index < response.Results.Length; index++)
        {
            var result = response.Results[index];
            var expected = index == 0 ? forward : inverse;
            var references = result.References ?? Array.Empty<ReferenceDescription>();
            if (result.StatusCode != UaStatusCodes.Good || result.ContinuationPoint is { Length: > 0 } || references.Length != (expected ? 1 : 0))
                throw new InvalidOperationException("The official reference mutation did not preserve the exact directed relationship count.");
            if (expected && (references[0].NodeId != new UaExpandedNodeId(index == 0 ? target : source)
                || references[0].IsForward != (index == 0) || references[0].ReferenceTypeId != UaNodeIds.Organizes
                || references[0].NodeClass != (index == 0 ? NodeClass.Variable : NodeClass.Object)))
                throw new InvalidOperationException("The official reference mutation changed target identity, direction or node class.");
        }
    }

    /// <summary>结果按请求位置准确比较，缺项、额外项和错误品质都不能以服务级Good掩盖。</summary>
    private static void Statuses(uint[]? actual, params uint[] expected)
    {
        if (actual == null || !actual.SequenceEqual(expected))
            throw new InvalidOperationException($"The official node management returned incorrect ordered per-item statuses: {string.Join(',', actual ?? Array.Empty<uint>())}.");
    }

    /// <summary>服务错误直接失败，后续逐项断言不承担服务级错误的替代判断。</summary>
    private static void Good(uint status)
    {
        if (status != UaStatusCodes.Good) throw new UaException(status, "The official node management service failed.");
    }
}
