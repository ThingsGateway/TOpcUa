using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>
/// 通过标准节点管理请求校验类别、属性、模型事务及引用索引，不直接操纵内部字典。
/// </summary>
public sealed class NodeManagementTests
{
    /// <summary>新节点和 URI 映射的固定应用身份，与标准命名空间明确区分。</summary>
    private const string ApplicationUri = "urn:node-management:tests";

    /// <summary>八种节点类别各使用对应标准属性正文及合法父关系。</summary>
    private static IEnumerable<TestCaseData> Classes()
    {
        yield return ClassCase("Object", NodeClass.Object, UaNodeIds.ObjectsFolder, UaNodeIds.Organizes,
            new ObjectAttributes { SpecifiedAttributes = (uint)NodeAttributesMask.EventNotifier, EventNotifier = (byte)EventNotifierType.SubscribeToEvents },
            UaAttributeIds.EventNotifier, UaVariant.FromByte((byte)EventNotifierType.SubscribeToEvents));
        yield return ClassCase("Variable", NodeClass.Variable, UaNodeIds.ObjectsFolder, UaNodeIds.Organizes,
            new VariableAttributes { SpecifiedAttributes = (uint)(NodeAttributesMask.DataType | NodeAttributesMask.Value), DataType = UaNodeIds.Int32, Value = UaVariant.FromInt32(17) },
            UaAttributeIds.Value, UaVariant.FromInt32(17));
        yield return ClassCase("Method", NodeClass.Method, UaNodeIds.Server, UaNodeIds.HasComponent,
            new MethodAttributes { SpecifiedAttributes = (uint)(NodeAttributesMask.Executable | NodeAttributesMask.UserExecutable), Executable = true, UserExecutable = true },
            UaAttributeIds.UserExecutable, UaVariant.FromBoolean(true));
        yield return ClassCase("ObjectType", NodeClass.ObjectType, UaNodeIds.BaseObjectType, UaNodeIds.HasSubtype,
            new ObjectTypeAttributes { SpecifiedAttributes = (uint)NodeAttributesMask.IsAbstract, IsAbstract = true },
            UaAttributeIds.IsAbstract, UaVariant.FromBoolean(true));
        yield return ClassCase("VariableType", NodeClass.VariableType, UaNodeIds.BaseVariableType, UaNodeIds.HasSubtype,
            new VariableTypeAttributes { SpecifiedAttributes = (uint)(NodeAttributesMask.DataType | NodeAttributesMask.ValueRank), DataType = UaNodeIds.Double, ValueRank = UaValueRanks.OneDimension },
            UaAttributeIds.ValueRank, UaVariant.FromInt32(UaValueRanks.OneDimension));
        yield return ClassCase("ReferenceType", NodeClass.ReferenceType, UaNodeIds.HasComponent, UaNodeIds.HasSubtype,
            new ReferenceTypeAttributes { SpecifiedAttributes = (uint)(NodeAttributesMask.Symmetric | NodeAttributesMask.InverseName), Symmetric = true, InverseName = new UaLocalizedText("OwnedBy", "en") },
            UaAttributeIds.InverseName, new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText("OwnedBy", "en")));
        yield return ClassCase("DataType", NodeClass.DataType, UaNodeIds.Int32, UaNodeIds.HasSubtype,
            new DataTypeAttributes { SpecifiedAttributes = (uint)NodeAttributesMask.IsAbstract, IsAbstract = true },
            UaAttributeIds.IsAbstract, UaVariant.FromBoolean(true));
        yield return ClassCase("View", NodeClass.View, UaNodeIds.ViewsFolder, UaNodeIds.Organizes,
            new ViewAttributes { SpecifiedAttributes = (uint)NodeAttributesMask.ContainsNoLoops, ContainsNoLoops = true },
            UaAttributeIds.ContainsNoLoops, UaVariant.FromBoolean(true));
    }

    /// <summary>每个类别都有独立稳定测试身份，断言正文属性和父引用同时落地。</summary>
    [TestCaseSource(nameof(Classes))]
    public void StandardNodeClassesKeepTheirDeclaredAttributes(NodeClass nodeClass, UaNodeId parent, UaNodeId reference,
        NodeAttributes attributes, uint attribute, UaVariant expected)
    {
        var space = new UaAddressSpace(ApplicationUri);
        var request = Node("managed-class", nodeClass, parent, reference, attributes);
        var result = space.CreateNode(request);
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(result.AddedNodeId, Is.EqualTo(new UaNodeId("managed-class", 1)));
        Assert.That(space.TryGetNode(result.AddedNodeId, out var node), Is.True);
        Assert.That(node!.NodeClass, Is.EqualTo(nodeClass));
        var value = node.Read(attribute);
        Assert.That(value.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(value.Value!.Value.Type, Is.EqualTo(expected.Type));
        Assert.That(value.Value.Value.Value, Is.EqualTo(expected.Value));
        Assert.That(space.Browse(new BrowseDescription
        {
            NodeId = parent,
            BrowseDirection = BrowseDirection.Forward,
            ReferenceTypeId = reference,
            ResultMask = UaBrowseResultMasks.All
        }).Count(item => item.NodeId.NodeId == result.AddedNodeId), Is.EqualTo(1));
        if (nodeClass is NodeClass.Object or NodeClass.Variable)
            Assert.That(space.Browse(new BrowseDescription
            {
                NodeId = result.AddedNodeId,
                ReferenceTypeId = UaNodeIds.HasTypeDefinition,
                BrowseDirection = BrowseDirection.Forward
            }).Single().NodeId.NodeId, Is.EqualTo(node.TypeDefinition));
    }

    /// <summary>声明和 URI 重新映射固定独占数组，用户访问位不能放大变量的总体访问能力。</summary>
    [Test]
    public void ManagedVariablesKeepSpecifiedAttributesShapesAndOwnership()
    {
        var space = new UaAddressSpace(ApplicationUri);
        var dimensions = new uint[] { 2, 3 };
        var initial = new[] { 1, 2, 3, 4, 5, 6 };
        var attributes = new VariableAttributes
        {
            SpecifiedAttributes = (uint)(NodeAttributesMask.DisplayName | NodeAttributesMask.Description | NodeAttributesMask.DataType
                | NodeAttributesMask.Value | NodeAttributesMask.ValueRank | NodeAttributesMask.ArrayDimensions | NodeAttributesMask.AccessLevel
                | NodeAttributesMask.UserAccessLevel | NodeAttributesMask.MinimumSamplingInterval | NodeAttributesMask.Historizing),
            DisplayName = new UaLocalizedText("Grid", "en"),
            Description = new UaLocalizedText("网格", "zh-CN"),
            DataType = UaNodeIds.Int32,
            ValueRank = UaValueRanks.TwoDimensions,
            ArrayDimensions = dimensions,
            Value = new UaVariant(UaBuiltInType.Int32, initial, true, new[] { 2, 3 }),
            AccessLevel = (byte)(AccessLevelType.CurrentRead | AccessLevelType.CurrentWrite),
            UserAccessLevel = (byte)AccessLevelType.CurrentRead,
            MinimumSamplingInterval = 2.5,
            Historizing = true
        };
        var request = Node("grid", NodeClass.Variable, UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, attributes);
        request.RequestedNewNodeId = new UaExpandedNodeId(new UaNodeId("grid"), ApplicationUri);
        initial[0] = 999;
        dimensions[0] = 999;
        var result = space.CreateNode(request);
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(result.AddedNodeId, Is.EqualTo(new UaNodeId("grid", 1)));
        space.TryGetNode(result.AddedNodeId, out var node);
        Assert.That(node!.Read(UaAttributeIds.Description).Value!.Value.Value, Is.EqualTo(new UaLocalizedText("网格", "zh-CN")));
        Assert.That(node.Read(UaAttributeIds.Value).Value!.Value.Value, Is.EqualTo(new[] { 1, 2, 3, 4, 5, 6 }));
        var returned = (uint[])node.Read(UaAttributeIds.ArrayDimensions).Value!.Value.Value!;
        Assert.That(returned, Is.EqualTo(new uint[] { 2, 3 }));
        returned[0] = 999;
        Assert.That(node.Read(UaAttributeIds.ArrayDimensions).Value!.Value.Value, Is.EqualTo(new uint[] { 2, 3 }));
        Assert.That(node.Read(UaAttributeIds.MinimumSamplingInterval).Value!.Value.GetDouble(), Is.EqualTo(2.5));
        Assert.That(node.Read(UaAttributeIds.Historizing).Value!.Value.GetBoolean(), Is.True);
        Assert.That(node.Write(new UaDataValue(new UaVariant(UaBuiltInType.Int32, new int[6], true, new[] { 2, 3 })), DateTime.UnixEpoch),
            Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        var automatic = Node("generated", NodeClass.Object, UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, new ObjectAttributes());
        automatic.RequestedNewNodeId = default;
        var added = space.CreateNode(automatic);
        Assert.That(added.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(added.AddedNodeId.NamespaceIndex, Is.EqualTo(1));
        Assert.That(added.AddedNodeId.Kind, Is.EqualTo((byte)IdType.Guid));
        Assert.That(added.AddedNodeId.GuidIdentifier, Is.Not.EqualTo(Guid.Empty));
    }

    /// <summary>无效请求的独立见证，名称不包含原始 URI 或生成对象正文。</summary>
    private static IEnumerable<TestCaseData> InvalidNodes()
    {
        yield return Invalid("BrowseName", item => item.BrowseName = default, UaStatusCodes.BadBrowseNameInvalid);
        yield return Invalid("Parent", item => item.ParentNodeId = new UaExpandedNodeId(new UaNodeId("missing", 1)), UaStatusCodes.BadParentNodeIdInvalid);
        yield return Invalid("RemoteParent", item => item.ParentNodeId = new UaExpandedNodeId(UaNodeIds.ObjectsFolder, ServerIndex: 1), UaStatusCodes.BadParentNodeIdInvalid);
        yield return Invalid("NamespaceUri", item => item.RequestedNewNodeId = new UaExpandedNodeId(new UaNodeId("test"), "urn:missing"), UaStatusCodes.BadNodeIdRejected);
        yield return Invalid("StandardNamespace", item => item.RequestedNewNodeId = new UaExpandedNodeId(new UaNodeId("test")), UaStatusCodes.BadNodeIdRejected);
        yield return Invalid("Reference", item => item.ReferenceTypeId = new UaNodeId("missing", 1), UaStatusCodes.BadReferenceTypeIdInvalid);
        yield return Invalid("AbstractReference", item => item.ReferenceTypeId = UaNodeIds.HierarchicalReferences, UaStatusCodes.BadReferenceTypeIdInvalid);
        yield return Invalid("NonHierarchicalParent", item => item.ReferenceTypeId = UaNodeIds.GeneratesEvent, UaStatusCodes.BadReferenceNotAllowed);
        yield return Invalid("NodeClass", item => item.NodeClass = NodeClass.Unspecified, UaStatusCodes.BadNodeClassInvalid);
        yield return Invalid("WrongAttributes", item => item.NodeAttributes = UaMessageEncoding.EncodeExtension(new ObjectAttributes()), UaStatusCodes.BadNodeAttributesInvalid);
        yield return Invalid("WrongTypeDefinition", item => item.TypeDefinition = new UaExpandedNodeId(UaNodeIds.BaseObjectType), UaStatusCodes.BadTypeDefinitionInvalid);
        yield return Invalid("InitialValueType", item => item.NodeAttributes = UaMessageEncoding.EncodeExtension(new VariableAttributes
        {
            SpecifiedAttributes = (uint)(NodeAttributesMask.DataType | NodeAttributesMask.Value),
            DataType = UaNodeIds.Int32,
            Value = new UaVariant(UaBuiltInType.String, "wrong")
        }), UaStatusCodes.BadTypeMismatch);
        yield return Invalid("Dimensions", item => item.NodeAttributes = UaMessageEncoding.EncodeExtension(new VariableAttributes
        {
            SpecifiedAttributes = (uint)(NodeAttributesMask.ArrayDimensions | NodeAttributesMask.ValueRank),
            ValueRank = UaValueRanks.Scalar,
            ArrayDimensions = new uint[] { 2 }
        }), UaStatusCodes.BadNodeAttributesInvalid);
        yield return Invalid("SamplingInterval", item => item.NodeAttributes = UaMessageEncoding.EncodeExtension(new VariableAttributes
        { SpecifiedAttributes = (uint)NodeAttributesMask.MinimumSamplingInterval, MinimumSamplingInterval = double.NaN }), UaStatusCodes.BadNodeAttributesInvalid);
        yield return Invalid("AttributeMask", item => item.NodeAttributes = UaMessageEncoding.EncodeExtension(new VariableAttributes
        { SpecifiedAttributes = (uint)NodeAttributesMask.Symmetric }), UaStatusCodes.BadNodeAttributesInvalid);
    }

    /// <summary>错误属性、引用或身份不能留下节点、父引用或占用标识，修正后相同身份立即可用。</summary>
    [TestCaseSource(nameof(InvalidNodes))]
    public void RejectedNodeCreationLeavesNoPartialModel(Action<AddNodesItem> mutate, uint expected)
    {
        var space = new UaAddressSpace(ApplicationUri);
        var request = Node("rejected", NodeClass.Variable, UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, new VariableAttributes());
        mutate(request);
        var result = space.CreateNode(request);
        Assert.That(result.StatusCode, Is.EqualTo(expected));
        Assert.That(result.AddedNodeId.IsNull, Is.True);
        Assert.That(space.TryGetNode(new UaNodeId("rejected", 1), out _), Is.False);
        Assert.That(space.Browse(new BrowseDescription { NodeId = UaNodeIds.ObjectsFolder, BrowseDirection = BrowseDirection.Forward })
            .Any(item => item.NodeId.NodeId == new UaNodeId("rejected", 1)), Is.False);
        Assert.That(space.CreateNode(Node("rejected", NodeClass.Object, UaNodeIds.ObjectsFolder, UaNodeIds.Organizes,
            new ObjectAttributes())).StatusCode, Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>同标识的并发创建只能提交一次，失败请求既不覆盖值也不增加重复父引用。</summary>
    [Test]
    public async Task ConcurrentCreationCommitsOneIdentityAndOneParentReference()
    {
        var space = new UaAddressSpace(ApplicationUri);
        var requests = Enumerable.Range(0, 16).Select(_ => Task.Run(() => space.CreateNode(Node("shared", NodeClass.Object,
            UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, new ObjectAttributes())))).ToArray();
        var results = await Task.WhenAll(requests);
        Assert.That(results.Count(item => item.StatusCode == UaStatusCodes.Good), Is.EqualTo(1));
        Assert.That(results.Count(item => item.StatusCode == UaStatusCodes.BadNodeIdExists && item.AddedNodeId.IsNull), Is.EqualTo(15));
        Assert.That(space.Browse(new BrowseDescription { NodeId = UaNodeIds.ObjectsFolder, BrowseDirection = BrowseDirection.Forward })
            .Count(item => item.NodeId.NodeId == new UaNodeId("shared", 1)), Is.EqualTo(1));
    }

    /// <summary>单向删除保留对边的类型语义，补回丢失方向及最终双向删除同步更新类型索引。</summary>
    [Test]
    public void DirectionalReferenceChangesKeepTheTypeGraphConsistent()
    {
        var space = new UaAddressSpace(ApplicationUri);
        var child = space.CreateNode(Node("derived", NodeClass.DataType, UaNodeIds.Int32, UaNodeIds.HasSubtype, new DataTypeAttributes())).AddedNodeId;
        Assert.That(space.FilterStorageType(child), Is.EqualTo(UaBuiltInType.Int32));
        var inverse = new DeleteReferencesItem
        {
            SourceNodeId = child,
            TargetNodeId = new UaExpandedNodeId(UaNodeIds.Int32),
            ReferenceTypeId = UaNodeIds.HasSubtype,
            IsForward = false
        };
        Assert.That(space.DeleteReference(inverse), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(space.FilterStorageType(child), Is.EqualTo(UaBuiltInType.Int32));
        Assert.That(space.AddReference(new AddReferencesItem
        {
            SourceNodeId = child,
            TargetNodeId = new UaExpandedNodeId(UaNodeIds.Int32),
            ReferenceTypeId = UaNodeIds.HasSubtype,
            IsForward = false
        }), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(space.Browse(new BrowseDescription
        {
            NodeId = child,
            BrowseDirection = BrowseDirection.Inverse,
            ReferenceTypeId = UaNodeIds.HasSubtype
        }).Single().NodeId.NodeId, Is.EqualTo(UaNodeIds.Int32));
        inverse.DeleteBidirectional = true;
        Assert.That(space.DeleteReference(inverse), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(space.FilterStorageType(child), Is.EqualTo(UaBuiltInType.Null));
        Assert.That(space.DeleteReference(inverse), Is.EqualTo(UaStatusCodes.UncertainReferenceNotDeleted));
        Assert.That(space.AddReference(new AddReferencesItem
        {
            SourceNodeId = UaNodeIds.Int32,
            TargetNodeId = new UaExpandedNodeId(child),
            ReferenceTypeId = UaNodeIds.HasSubtype,
            IsForward = true,
            TargetNodeClass = NodeClass.ObjectType
        }), Is.EqualTo(UaStatusCodes.BadNodeClassInvalid));
    }

    /// <summary>保留目标引用的删除仍能浏览悬空身份，路径解析和旧对象读取不能抛内部字典异常。</summary>
    [TestCase(false, TestName = "NodeDeletion_KeepTargetReferences")]
    [TestCase(true, TestName = "NodeDeletion_RemoveTargetReferences")]
    public void NodeDeletionRetiresTheInstanceAndHonoursReferenceCleanup(bool targets)
    {
        var space = new UaAddressSpace(ApplicationUri);
        var id = space.CreateNode(Node("deleted", NodeClass.Object, UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, new ObjectAttributes())).AddedNodeId;
        space.TryGetNode(id, out var old);
        Assert.That(space.DeleteNode(new DeleteNodesItem { NodeId = id, DeleteTargetReferences = targets }), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(space.TryGetNode(id, out _), Is.False);
        Assert.That(old!.Read(UaAttributeIds.NodeId).StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        Assert.That(space.Browse(new BrowseDescription { NodeId = UaNodeIds.ObjectsFolder, BrowseDirection = BrowseDirection.Forward })
            .Any(item => item.NodeId.NodeId == id), Is.EqualTo(!targets));
        Assert.That(space.Translate(new BrowsePath
        {
            StartingNode = UaNodeIds.ObjectsFolder,
            RelativePath = new RelativePath
            {
                Elements = new[] { new RelativePathElement { ReferenceTypeId = UaNodeIds.Organizes,
                TargetName = new UaQualifiedName(1, "deleted") } }
            }
        }).StatusCode, Is.EqualTo(UaStatusCodes.BadNoMatch));
        Assert.That(space.CreateNode(Node("deleted", NodeClass.Object, UaNodeIds.ObjectsFolder, UaNodeIds.Organizes,
            new ObjectAttributes())).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(old.Read(UaAttributeIds.NodeId).StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        Assert.That(space.DeleteNode(new DeleteNodesItem { NodeId = UaNodeIds.Server }), Is.EqualTo(UaStatusCodes.BadNoDeleteRights));
    }

    /// <summary>外部引用通过 ServerArray 固定所属服务器，保留命名空间 URI、完整字符串身份和方向，删除只影响本地边。</summary>
    [Test]
    public void RemoteReferencesKeepStableServerAndNamespaceIdentities()
    {
        var space = new UaAddressSpace(ApplicationUri);
        var request = new AddReferencesItem
        {
            SourceNodeId = UaNodeIds.ObjectsFolder,
            ReferenceTypeId = UaNodeIds.Organizes,
            IsForward = true,
            TargetServerUri = "urn:remote:server",
            TargetNodeId = new UaExpandedNodeId(new UaNodeId("remote;value"), "urn:remote:model"),
            TargetNodeClass = NodeClass.Variable
        };
        Assert.That(space.AddReference(request), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(space.AddReference(request), Is.EqualTo(UaStatusCodes.BadDuplicateReferenceNotAllowed));
        space.TryGetNode(UaNodeIds.ServerArray, out var servers);
        Assert.That(servers!.Read(UaAttributeIds.Value).Value!.Value.Value, Is.EqualTo(new[] { ApplicationUri, "urn:remote:server" }));
        var description = new BrowseDescription
        {
            NodeId = UaNodeIds.ObjectsFolder,
            ReferenceTypeId = UaNodeIds.Organizes,
            BrowseDirection = BrowseDirection.Forward,
            NodeClassMask = (uint)NodeClass.Variable,
            ResultMask = UaBrowseResultMasks.All
        };
        var external = space.Browse(description).Single();
        Assert.That(external.NodeId, Is.EqualTo(new UaExpandedNodeId(new UaNodeId("remote;value"), "urn:remote:model", 1)));
        Assert.That(external.NodeClass, Is.EqualTo(NodeClass.Variable));
        Assert.That(external.IsForward, Is.True);
        Assert.That(external.ReferenceTypeId, Is.EqualTo(UaNodeIds.Organizes));
        Assert.That(external.BrowseName.Name, Is.Null);
        Assert.That(space.DeleteReference(new DeleteReferencesItem
        {
            SourceNodeId = request.SourceNodeId,
            ReferenceTypeId = request.ReferenceTypeId,
            IsForward = true,
            TargetNodeId = external.NodeId,
            DeleteBidirectional = true
        }), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(space.Browse(description), Is.Empty);
        Assert.That(servers.Read(UaAttributeIds.Value).Value!.Value.Value, Is.EqualTo(new[] { ApplicationUri, "urn:remote:server" }));
        request.ReferenceTypeId = UaNodeIds.HasTypeDefinition;
        Assert.That(space.AddReference(request), Is.EqualTo(UaStatusCodes.BadReferenceLocalOnly));
        request.ReferenceTypeId = UaNodeIds.Organizes;
        request.TargetNodeId = external.NodeId with { ServerIndex = 2 };
        request.TargetServerUri = null;
        Assert.That(space.AddReference(request), Is.EqualTo(UaStatusCodes.BadTargetNodeIdInvalid));
        request.TargetNodeId = new UaExpandedNodeId(UaNodeIds.Server);
        request.TargetServerUri = ApplicationUri;
        request.TargetNodeClass = NodeClass.Object;
        Assert.That(space.AddReference(request), Is.EqualTo(UaStatusCodes.BadDuplicateReferenceNotAllowed));
    }

    /// <summary>实例继承变量类型的声明、缺省值和维度，只允许进一步收紧合同，失败不留下新节点。</summary>
    [Test]
    public void VariableInstancesInheritTypeDefaultsAndRejectBroaderContracts()
    {
        var space = new UaAddressSpace(ApplicationUri);
        var type = space.CreateNode(Node("array-type", NodeClass.VariableType, UaNodeIds.BaseDataVariableType, UaNodeIds.HasSubtype,
            new VariableTypeAttributes
            {
                SpecifiedAttributes = (uint)(NodeAttributesMask.DataType | NodeAttributesMask.ValueRank | NodeAttributesMask.ArrayDimensions | NodeAttributesMask.Value),
                DataType = UaNodeIds.Int32,
                ValueRank = UaValueRanks.OneDimension,
                ArrayDimensions = new uint[] { 3 },
                Value = new UaVariant(UaBuiltInType.Int32, new[] { 4, 6 }, true)
            }));
        Assert.That(type.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var request = Node("array-instance", NodeClass.Variable, UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, new VariableAttributes());
        request.TypeDefinition = new UaExpandedNodeId(type.AddedNodeId);
        var created = space.CreateNode(request);
        Assert.That(created.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        space.TryGetNode(created.AddedNodeId, out var instance);
        Assert.That(instance!.DataType, Is.EqualTo(UaNodeIds.Int32));
        Assert.That(instance.ValueRank, Is.EqualTo(UaValueRanks.OneDimension));
        Assert.That(instance.Read(UaAttributeIds.ArrayDimensions).Value!.Value.Value, Is.EqualTo(new uint[] { 3 }));
        Assert.That(instance.Read(UaAttributeIds.Value).Value!.Value.Value, Is.EqualTo(new[] { 4, 6 }));
        var invalid = Node("invalid-instance", NodeClass.Variable, UaNodeIds.ObjectsFolder, UaNodeIds.Organizes,
            new VariableAttributes
            {
                SpecifiedAttributes = (uint)(NodeAttributesMask.DataType | NodeAttributesMask.ValueRank | NodeAttributesMask.Value),
                DataType = UaNodeIds.BaseDataType,
                ValueRank = UaValueRanks.Any,
                Value = new UaVariant(UaBuiltInType.String, "too broad")
            });
        invalid.TypeDefinition = request.TypeDefinition;
        Assert.That(space.CreateNode(invalid).StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        invalid.NodeAttributes = UaMessageEncoding.EncodeExtension(new VariableAttributes
        {
            SpecifiedAttributes = (uint)NodeAttributesMask.ArrayDimensions,
            ArrayDimensions = new uint[] { 4 }
        });
        Assert.That(space.CreateNode(invalid).StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(space.TryGetNode(new UaNodeId("invalid-instance", 1), out _), Is.False);
    }

    /// <summary>构造独立标准请求正文，测试输入使用字符串身份，避免混淆应用标识和标准编号。</summary>
    internal static AddNodesItem Node(string id, NodeClass nodeClass, UaNodeId parent, UaNodeId reference, NodeAttributes attributes)
    {
        return new AddNodesItem
        {
            RequestedNewNodeId = new UaExpandedNodeId(new UaNodeId(id, 1)),
            BrowseName = new UaQualifiedName(1, id),
            ParentNodeId = new UaExpandedNodeId(parent),
            ReferenceTypeId = reference,
            NodeClass = nodeClass,
            NodeAttributes = UaMessageEncoding.EncodeExtension(attributes)
        };
    }

    /// <summary>每种类别的完整输入和独立属性预期共享同一稳定显示名。</summary>
    private static TestCaseData ClassCase(string name, NodeClass nodeClass, UaNodeId parent, UaNodeId reference,
        NodeAttributes attributes, uint attribute, UaVariant expected)
        => new TestCaseData(nodeClass, parent, reference, attributes, attribute, expected).SetName("ManagedNodeClass_" + name);

    /// <summary>错误向量按语义命名，避免委托或复杂正文造成显示名碰撞。</summary>
    private static TestCaseData Invalid(string name, Action<AddNodesItem> mutate, uint status)
        => new TestCaseData(mutate, status).SetName("ManagedNodeRejected_" + name);
}
