using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>
/// 地址空间中的稳定节点合同，数据值及可写元数据在节点锁内原子发布。
/// </summary>
public sealed class UaNode
{
    /// <summary>
    /// 标准最小采样间隔的未知值，除此之外只允许连续采样的零或有限正毫秒数。
    /// </summary>
    private const double IndeterminateSamplingInterval = -1;

    /// <summary>属性写入与服务端声明更新共同支持的访问位，不发布当前实现无法执行的扩展能力。</summary>
    private const AccessLevelType SupportedAccessLevels = AccessLevelType.CurrentRead | AccessLevelType.CurrentWrite | AccessLevelType.HistoryRead
        | AccessLevelType.HistoryWrite | AccessLevelType.SemanticChange | AccessLevelType.StatusWrite | AccessLevelType.TimestampWrite;

    /// <summary>
    /// 未提供显式访问位时使用构造参数的默认能力，不额外保存与运行时属性矛盾的可写开关。
    /// </summary>
    private readonly AccessLevelType _defaultAccessLevel;

    /// <summary>
    /// 初始限定名称的命名空间在首份运行时快照发布前使用。
    /// </summary>
    private readonly ushort _browseNamespaceIndex;
    /// <summary>初始浏览名通过原子引用读取，快照发布后仅上下文读取器保留其固定字段绑定。</summary>
    private string? _initialBrowseName;
    /// <summary>
    /// 初始显示文本在读取状态前捕获，快照发布后解除节点对旧文本的额外持有。
    /// </summary>
    private string? _initialDisplayText;
    /// <summary>初始显示语言与文本均在读取状态前捕获，确保发布及清空期间读取完整的旧值或新快照。</summary>
    private string? _initialDisplayLocale;
    /// <summary>
    /// 初始事件能力供未创建运行时覆写的节点直接使用。
    /// </summary>
    private readonly EventNotifierType _eventNotifier;
    /// <summary>
    /// 构造时的变量数据类型只在显式声明写入后被元数据覆写。
    /// </summary>
    private readonly UaNodeId _dataType;
    /// <summary>
    /// 构造时的秩不随普通数值更新改变，在线声明在模型锁内验证。
    /// </summary>
    private readonly int _valueRank;
    /// <summary>
    /// 保护节点值的读取、业务更新及协议写入。
    /// </summary>
    private readonly object _valueGate = new();

    /// <summary>
    /// 已经发布的数据值快照。
    /// </summary>
    private UaDataValue _value;

    /// <summary>
    /// 类型节点按需保存编码定义，普通变量仅保留空引用。
    /// </summary>
    private readonly UaNodeDefinition? _dataTypeDefinition;

    /// <summary>
    /// 初始配置与运行时快照共用单一状态引用，首次修改后解除旧配置的节点持有关系。
    /// </summary>
    private IUaNodeState? _metadata;

    /// <summary>从捕获的同一状态读取配置，在途写入继续持有其原始配置。</summary>
    private static UaNodeOptions? GetOptions(IUaNodeState? state) => state?.Options;

    /// <summary>初始说明来自构造配置，发生显示更新后只采用当前快照中的说明。</summary>
    private static UaLocalizedText? GetDescription(IUaNodeState? state)
        => state is UaNodeMetadata metadata ? metadata.Description : state?.Options?.Description;

    /// <summary>在节点锁内先发布完整快照，再按相同原子顺序释放初始文本；读取方先取初值再取快照。</summary>
    private void PublishMetadata(UaNodeMetadata metadata)
    {
        Volatile.Write(ref _metadata, metadata);
        Volatile.Write(ref _initialDisplayText, null);
        Volatile.Write(ref _initialDisplayLocale, null);
        if (metadata.Options?.ContextValueReader == null) Volatile.Write(ref _initialBrowseName, null);
    }

    /// <summary>
    /// 角色属性写入先编译再发布不可变表，普通授权读取不分配DTO或建立字典。
    /// </summary>
    private UaRolePermissions? _rolePermissions;

    /// <summary>
    /// 独占编译后的第一层角色许可，不保留宿主可修改的RolePermissionType对象。
    /// </summary>
    internal UaRolePermissions? RolePermissions => Volatile.Read(ref _rolePermissions);

    /// <summary>导入模型的默认权限仅在节点及当前命名空间均未声明时应用，不增加普通节点的额外字段。</summary>
    internal UaRolePermissions? ModelRolePermissions => GetOptions(Volatile.Read(ref _metadata))?.ModelRolePermissions;
    /// <summary>导入模型的默认安全限制保持来源，不能压过当前命名空间或节点自身的显式零。</summary>
    internal AccessRestrictionType? ModelAccessRestrictions => GetOptions(Volatile.Read(ref _metadata))?.ModelAccessRestrictions;

    /// <summary>标准诊断实例补充会话所有权限制；普通节点不安装回调，不改变原有权限策略。</summary>
    internal uint CheckContextAccess(UaAuthorizationContext context, PermissionType permission)
        => GetOptions(Volatile.Read(ref _metadata))?.ContextAccess?.Invoke(context, permission) ?? UaStatusCodes.Good;

    /// <summary>
    /// 第二层用户角色许可在相同角色上求交，不能跨角色组合错误放行。
    /// </summary>
    internal UaRolePermissions? UserRolePermissions { get; }

    /// <summary>
    /// 节点显式安全限制，未声明时由会话授权策略选择默认值。
    /// </summary>
    internal AccessRestrictionType? AccessRestrictions => GetOptions(Volatile.Read(ref _metadata))?.AccessRestrictions;
    /// <summary>仅驱动创建的临时诊断实例排除在持久应用图之外，宿主普通节点保留严格模型绑定。</summary>
    internal bool VolatileDiagnostics => GetOptions(Volatile.Read(ref _metadata))?.VolatileDiagnostics ?? false;

    /// <summary>
    /// 由地址空间的类型定义引用更新，读取和替换与节点值共用短锁。
    /// </summary>
    private UaNodeId _typeDefinition;

    /// <summary>
    /// 已移除实例保持独立退场状态，原监控项不能悄悄绑定同标识的新节点。
    /// </summary>
    private int _deleted;

    /// <summary>
    /// 固定模型身份与声明类型，复制可变属性输入；运行时数据及可写元数据通过节点锁发布。
    /// </summary>
    public UaNode(UaNodeId nodeId, NodeClass nodeClass, UaQualifiedName browseName, UaLocalizedText displayName,
        UaNodeId dataType = default, UaDataValue value = default, bool writable = false, int valueRank = UaValueRanks.Scalar,
        UaNodeId typeDefinition = default, IUaEncodable? dataTypeDefinition = null, UaMethod? method = null,
        EventNotifierType eventNotifier = default, UaNodeOptions? options = null)
    {
        if (nodeId.IsNull)
        {
            throw new ArgumentException("Address space nodes require a non-null identifier.", nameof(nodeId));
        }

        if (dataTypeDefinition != null && (nodeClass != NodeClass.DataType
            || dataTypeDefinition is not (StructureDefinition or EnumDefinition)))
        {
            throw new ArgumentException("DataTypeDefinition requires a DataType node and a standard definition.", nameof(dataTypeDefinition));
        }

        if (method != null && nodeClass != NodeClass.Method)
        {
            throw new ArgumentException("A UA method binding requires a Method node.", nameof(method));
        }

        if ((options?.ValueReader != null || options?.ContextValueReader != null || options?.ValueWriter != null || options?.ContextValueWriter != null
            || options?.ValueWriterAsync != null)
            && nodeClass is not (NodeClass.Variable or NodeClass.VariableType))
            throw new ArgumentException("A dynamic value reader requires a variable node.", nameof(options));
        if (options?.ValueWriterAsync != null && (nodeClass != NodeClass.Variable
            || options.ValueWriter != null || options.ContextValueWriter != null))
            throw new ArgumentException("An asynchronous value writer requires a variable with a single write handler.", nameof(options));

        if (eventNotifier != default && nodeClass is not (NodeClass.Object or NodeClass.View))
            throw new ArgumentException("EventNotifier requires an Object or View node.", nameof(eventNotifier));

        NodeId = nodeId;
        NodeClass = nodeClass;
        _browseNamespaceIndex = browseName.NamespaceIndex;
        _initialBrowseName = browseName.Name;
        _initialDisplayText = displayName.Text;
        _initialDisplayLocale = displayName.Locale;
        _dataType = dataType;
        _value = value;
        _defaultAccessLevel = AccessLevelType.CurrentRead | (writable ? AccessLevelType.CurrentWrite : default);
        _valueRank = valueRank;
        _typeDefinition = typeDefinition;
        Method = method;
        _eventNotifier = eventNotifier;
        if (options != null && !ValidMinimumSamplingInterval(options.MinimumSamplingInterval))
            throw new ArgumentOutOfRangeException(nameof(options), "MinimumSamplingInterval requires an indeterminate, continuous or finite positive value.");
        if (options?.AccessRestrictions is { } restrictions) UaAuthorizationPolicy.ValidateRestrictions(restrictions);
        if (options?.ModelAccessRestrictions is { } modelRestrictions) UaAuthorizationPolicy.ValidateRestrictions(modelRestrictions);
        _rolePermissions = options?.RolePermissions == null ? null : new UaRolePermissions(options.RolePermissions);
        UserRolePermissions = options?.UserRolePermissions == null ? null : new UaRolePermissions(options.UserRolePermissions);
        var captured = options == null || options.ArrayDimensions == null && options.RolePermissions == null
            && options.UserRolePermissions == null
            ? options : options with
            {
                ArrayDimensions = options.ArrayDimensions?.AsSpan().ToArray(),
                RolePermissions = null,
                UserRolePermissions = null
            };
        _metadata = captured;
        _dataTypeDefinition = dataTypeDefinition == null ? null : new(UaMessageEncoding.EncodeExtension(dataTypeDefinition));
    }

    /// <summary>标准类型借用源生成器私有的固定编码正文；属性读回仍复制正文，运行时覆写只属于当前节点。</summary>
    internal UaNode(UaNodeId nodeId, UaQualifiedName browseName, UaLocalizedText displayName,
        bool isAbstract, UaExtensionObject standardDefinition)
        : this(nodeId, NodeClass.DataType, browseName, displayName,
            options: isAbstract ? new UaNodeOptions { IsAbstract = true } : null)
    {
        _dataTypeDefinition = new(standardDefinition);
    }

    /// <summary>
    /// 当前地址空间内的稳定节点标识。
    /// </summary>
    public UaNodeId NodeId { get; }

    /// <summary>
    /// 节点种类决定可以读取的标准属性。
    /// </summary>
    public NodeClass NodeClass { get; }

    /// <summary>宿主提供给异步写入回调的关联对象，节点存活期间保持同一引用，不参与协议编码。</summary>
    public object? ValueWriteState { get; init; }

    /// <summary>
    /// 浏览路径中使用的命名空间限定名称。
    /// </summary>
    public UaQualifiedName BrowseName
    {
        get
        {
            var initialName = Volatile.Read(ref _initialBrowseName);
            return Volatile.Read(ref _metadata) is UaNodeMetadata metadata
                ? metadata.BrowseName : new(_browseNamespaceIndex, initialName);
        }
    }

    /// <summary>
    /// 面向客户端的本地化节点名称。
    /// </summary>
    public UaLocalizedText DisplayName
    {
        get
        {
            var initialText = Volatile.Read(ref _initialDisplayText);
            var initialLocale = Volatile.Read(ref _initialDisplayLocale);
            return Volatile.Read(ref _metadata) is UaNodeMetadata metadata
                ? metadata.DisplayName : new(initialText, initialLocale);
        }
    }

    /// <summary>
    /// 变量值的数据类型标识，与对象类型定义分开。
    /// </summary>
    public UaNodeId DataType => GetOptions(Volatile.Read(ref _metadata))?.DataTypeOverride ?? _dataType;

    /// <summary>
    /// 负一表示标量，其他值按 OPC UA 数组秩合同解释。
    /// </summary>
    public int ValueRank => GetOptions(Volatile.Read(ref _metadata))?.ValueRankOverride ?? _valueRank;

    /// <summary>
    /// 是否允许客户端写入当前变量值。
    /// </summary>
    public bool Writable => (AccessLevel & AccessLevelType.CurrentWrite) != 0;

    /// <summary>
    /// 对象或变量的类型定义标识。
    /// </summary>
    public UaNodeId TypeDefinition
    {
        get
        {
            lock (_valueGate)
                return _typeDefinition;
        }
    }

    /// <summary>
    /// 地址空间在模型锁内校验引用后提交实际类型，不允许外部绕过模型约束。
    /// </summary>
    internal void SetTypeDefinition(UaNodeId value)
    {
        lock (_valueGate)
            _typeDefinition = value;
    }

    /// <summary>
    /// 类型的抽象声明参与实例化和引用类型准入，缺省普通节点为非抽象。
    /// </summary>
    internal bool IsAbstract => GetOptions(Volatile.Read(ref _metadata))?.IsAbstract ?? false;

    /// <summary>
    /// 当前变量最短采样能力供创建、修改及实际采样共同使用，读取不构造协议DataValue。
    /// </summary>
    internal double MinimumSamplingInterval => GetOptions(Volatile.Read(ref _metadata))?.MinimumSamplingInterval ?? 0;

    /// <summary>
    /// 值校验借用节点安装时复制的维度，不在每次协议写入中构造属性响应。
    /// </summary>
    internal uint[]? DimensionLimits => GetOptions(Volatile.Read(ref _metadata))?.ArrayDimensions;

    /// <summary>
    /// 地址空间移除节点后使仍持有该实例的监控项和业务调用获得明确的未知节点状态。
    /// </summary>
    internal void MarkDeleted()
    {
        lock (_valueGate)
            Volatile.Write(ref _deleted, 1);
    }

    /// <summary>
    /// 已退役实例不可重新安装，避免旧监控项随同标识节点重建而悄悄恢复。
    /// </summary>
    internal bool IsDeleted => Volatile.Read(ref _deleted) != 0;
    /// <summary>只有目录安装的条件根节点能启用按客户端过滤保留，普通宿主瞬态事件不能自行冒充条件。</summary>
    internal bool ConditionFilteredRetain => GetOptions(Volatile.Read(ref _metadata))?.ConditionFilteredRetain ?? false;

    /// <summary>
    /// 静态访问合同与值写权限保持一致，历史等附加位分别保留。
    /// </summary>
    private AccessLevelType AccessLevel => GetOptions(Volatile.Read(ref _metadata))?.AccessLevel ?? _defaultAccessLevel;

    /// <summary>
    /// 方法节点的固定签名与执行状态，必须通过地址空间 AddMethod 同时发布参数属性。
    /// </summary>
    public UaMethod? Method { get; }

    /// <summary>
    /// 对象或视图可订阅和历史事件的标准能力位，创建监控项时检查实际能力。
    /// </summary>
    public EventNotifierType EventNotifier => GetOptions(Volatile.Read(ref _metadata))?.EventNotifierOverride ?? _eventNotifier;

    /// <summary>
    /// 读取适用于当前节点种类的属性，不适用的属性返回逐操作错误。
    /// </summary>
    public UaDataValue Read(uint attributeId, UaNumericRange? range = null)
        => ReadCore(attributeId, range, null);

    /// <summary>动态正文在节点锁外取得；上下文只供标准诊断筛选，不改变普通变量的读取和范围合同。</summary>
    private UaDataValue ReadCore(uint attributeId, UaNumericRange? range, UaAuthorizationContext? authorization)
    {
        if (Volatile.Read(ref _deleted) != 0)
            return new UaDataValue(null, UaStatusCodes.BadNodeIdUnknown);
        if (attributeId == UaAttributeIds.Value)
        {
            if (NodeClass is not (NodeClass.Variable or NodeClass.VariableType))
            {
                return new UaDataValue(null, UaStatusCodes.BadAttributeIdInvalid);
            }

            Func<UaDataValue>? reader;
            Func<UaAuthorizationContext?, string?, UaDataValue>? contextReader;
            lock (_valueGate)
            {
                var currentOptions = GetOptions(_metadata);
                var access = currentOptions?.AccessLevel ?? _defaultAccessLevel;
                var user = access & (currentOptions?.UserAccessLevel ?? access);
                if (NodeClass == NodeClass.Variable && (access & AccessLevelType.CurrentRead) == 0)
                    return new UaDataValue(null, UaStatusCodes.BadNotReadable);
                if (NodeClass == NodeClass.Variable && (user & AccessLevelType.CurrentRead) == 0)
                    return new UaDataValue(null, UaStatusCodes.BadUserAccessDenied);
                reader = currentOptions?.ValueReader;
                contextReader = currentOptions?.ContextValueReader;
                if (reader == null && contextReader == null) return ApplyRange(_value, range);
            }
            UaDataValue result;
            try { result = contextReader == null ? reader!() : contextReader(authorization, Volatile.Read(ref _initialBrowseName)); }
            catch (UaException exception) { result = new UaDataValue(null, exception.StatusCode); }
            var status = CheckReadAccess(PermissionType.Read);
            return status == UaStatusCodes.Good ? ApplyRange(result, range) : new UaDataValue(null, status);
        }
        if (attributeId is UaAttributeIds.BrowseName or UaAttributeIds.DisplayName or UaAttributeIds.Description)
        {
            var initialName = Volatile.Read(ref _initialBrowseName);
            var initialText = Volatile.Read(ref _initialDisplayText);
            var initialLocale = Volatile.Read(ref _initialDisplayLocale);
            var state = Volatile.Read(ref _metadata);
            var metadata = state as UaNodeMetadata;
            var displayName = metadata?.DisplayName ?? new UaLocalizedText(initialText, initialLocale);
            var presentation = attributeId == UaAttributeIds.BrowseName
                ? new UaVariant(UaBuiltInType.QualifiedName, metadata?.BrowseName ?? new UaQualifiedName(_browseNamespaceIndex, initialName))
                : new UaVariant(UaBuiltInType.LocalizedText,
                    attributeId == UaAttributeIds.DisplayName ? displayName : GetDescription(state) ?? displayName);
            return ApplyRange(new UaDataValue(presentation), range);
        }
        var options = GetOptions(Volatile.Read(ref _metadata));
        UaVariant? value = attributeId switch
        {
            UaAttributeIds.NodeId => new UaVariant(UaBuiltInType.NodeId, NodeId),
            UaAttributeIds.NodeClass => UaVariant.FromInt32((int)NodeClass),
            UaAttributeIds.WriteMask => UaVariant.FromUInt32(options?.WriteMask ?? 0),
            UaAttributeIds.UserWriteMask => UaVariant.FromUInt32((options?.UserWriteMask ?? 0) & (options?.WriteMask ?? 0)),
            UaAttributeIds.IsAbstract when NodeClass is NodeClass.DataType or NodeClass.ObjectType or NodeClass.VariableType or NodeClass.ReferenceType
                => UaVariant.FromBoolean(options?.IsAbstract ?? false),
            UaAttributeIds.Symmetric when NodeClass == NodeClass.ReferenceType => UaVariant.FromBoolean(options?.Symmetric ?? false),
            UaAttributeIds.InverseName when NodeClass == NodeClass.ReferenceType => new UaVariant(UaBuiltInType.LocalizedText, options?.InverseName ?? default),
            UaAttributeIds.ContainsNoLoops when NodeClass == NodeClass.View => UaVariant.FromBoolean(options?.ContainsNoLoops ?? false),
            UaAttributeIds.EventNotifier when NodeClass is NodeClass.Object or NodeClass.View
                => UaVariant.FromByte((byte)(options?.EventNotifierOverride ?? _eventNotifier)),
            UaAttributeIds.DataType when NodeClass is NodeClass.Variable or NodeClass.VariableType
                => new UaVariant(UaBuiltInType.NodeId, options?.DataTypeOverride ?? _dataType),
            UaAttributeIds.ValueRank when NodeClass is NodeClass.Variable or NodeClass.VariableType
                => UaVariant.FromInt32(options?.ValueRankOverride ?? _valueRank),
            UaAttributeIds.ArrayDimensions when NodeClass is NodeClass.Variable or NodeClass.VariableType
                => new UaVariant(UaBuiltInType.UInt32, options?.ArrayDimensions?.AsSpan().ToArray() ?? Array.Empty<uint>(), true),
            UaAttributeIds.AccessLevel when NodeClass == NodeClass.Variable => UaVariant.FromByte((byte)(options?.AccessLevel ?? _defaultAccessLevel)),
            UaAttributeIds.AccessLevelEx when NodeClass == NodeClass.Variable => UaVariant.FromUInt32((uint)(options?.AccessLevel ?? _defaultAccessLevel)),
            UaAttributeIds.UserAccessLevel when NodeClass == NodeClass.Variable => UaVariant.FromByte((byte)
                ((options?.AccessLevel ?? _defaultAccessLevel) & (options?.UserAccessLevel ?? options?.AccessLevel ?? _defaultAccessLevel))),
            UaAttributeIds.MinimumSamplingInterval when NodeClass == NodeClass.Variable => UaVariant.FromDouble(options?.MinimumSamplingInterval ?? 0),
            UaAttributeIds.Historizing when NodeClass == NodeClass.Variable => UaVariant.FromBoolean(options?.Historizing ?? false),
            UaAttributeIds.Executable when NodeClass == NodeClass.Method => UaVariant.FromBoolean(Method?.Executable ?? options?.Executable ?? false),
            UaAttributeIds.UserExecutable when NodeClass == NodeClass.Method => UaVariant.FromBoolean(Method != null
                ? Method is { Executable: true, UserExecutable: true } : options is { Executable: true, UserExecutable: true }),
            UaAttributeIds.RolePermissions when RolePermissions != null
                => new UaVariant(UaBuiltInType.ExtensionObject, RolePermissions.Encode(), true),
            UaAttributeIds.UserRolePermissions when UserRolePermissions != null
                => new UaVariant(UaBuiltInType.ExtensionObject, UserRolePermissions.Encode(), true),
            UaAttributeIds.AccessRestrictions when AccessRestrictions is { } restrictions => UaVariant.FromUInt16((ushort)restrictions),
            UaAttributeIds.DataTypeDefinition when NodeClass == NodeClass.DataType => ReadDataTypeDefinition(options),
            _ => null
        };
        return value == null ? new UaDataValue(null, UaStatusCodes.BadAttributeIdInvalid) : ApplyRange(new UaDataValue(value), range);
    }

    /// <summary>
    /// 类型定义读回返回独占正文，调用方不能通过修改字节数组污染服务器声明。
    /// </summary>
    private UaVariant? ReadDataTypeDefinition(UaNodeOptions? metadata)
    {
        var definition = metadata?.DataTypeDefinitionOverride ?? (_dataTypeDefinition?.Value ?? default);
        return definition.EncodingId.IsNull ? null : new UaVariant(UaBuiltInType.ExtensionObject,
            definition with { Body = definition.Body?.AsSpan().ToArray() });
    }

    /// <summary>
    /// 线上属性读取先执行当前会话权限，再收紧用户能力属性；宿主本地读取仍使用可信入口。
    /// </summary>
    internal UaDataValue ReadAuthorized(uint attributeId, UaAuthorizationContext? authorization, UaNumericRange? range = null)
    {
        if (authorization == null) return Read(attributeId, range);
        var permission = attributeId == UaAttributeIds.Value ? PermissionType.Read
            : attributeId is UaAttributeIds.RolePermissions or UaAttributeIds.UserRolePermissions ? PermissionType.ReadRolePermissions : PermissionType.Browse;
        var status = authorization.Check(this, permission);
        if (status != UaStatusCodes.Good) return new UaDataValue(null, status);
        if (attributeId == UaAttributeIds.UserRolePermissions)
            return ApplyRange(new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, authorization.UserPermissions(this), true)), range);
        var result = ReadCore(attributeId, range, authorization);
        if (attributeId == UaAttributeIds.Value && GetOptions(Volatile.Read(ref _metadata)) is { } dynamicMetadata
            && (dynamicMetadata.ValueReader != null || dynamicMetadata.ContextValueReader != null))
        {
            status = authorization.Check(this, permission);
            if (status != UaStatusCodes.Good) return new UaDataValue(null, status);
        }
        if (result.Value is not { } value || result.StatusCode != UaStatusCodes.Good) return result;
        if (attributeId == UaAttributeIds.UserAccessLevel)
        {
            var permissions = authorization.Permissions(this);
            var access = (AccessLevelType)value.GetByte();
            if ((permissions & PermissionType.Read) == 0) access &= ~AccessLevelType.CurrentRead;
            if ((permissions & PermissionType.Write) == 0) access &= ~(AccessLevelType.CurrentWrite | AccessLevelType.StatusWrite | AccessLevelType.TimestampWrite);
            if ((permissions & PermissionType.ReadHistory) == 0) access &= ~AccessLevelType.HistoryRead;
            if ((permissions & (PermissionType.InsertHistory | PermissionType.ModifyHistory | PermissionType.DeleteHistory)) == 0)
                access &= ~AccessLevelType.HistoryWrite;
            result = result with { Value = UaVariant.FromByte((byte)access) };
        }
        else if (attributeId == UaAttributeIds.UserExecutable)
            result = result with { Value = UaVariant.FromBoolean(value.GetBoolean() && authorization.Check(this, PermissionType.Call) == UaStatusCodes.Good) };
        else if (attributeId == UaAttributeIds.UserWriteMask)
        {
            var permissions = authorization.Permissions(this);
            var mask = (AttributeWriteMask)value.GetUInt32();
            const AttributeWriteMask specialized = AttributeWriteMask.RolePermissions | AttributeWriteMask.Historizing;
            if ((permissions & PermissionType.WriteAttribute) == 0) mask &= specialized;
            if ((permissions & PermissionType.WriteRolePermissions) == 0) mask &= ~AttributeWriteMask.RolePermissions;
            if ((permissions & PermissionType.WriteHistorizing) == 0) mask &= ~AttributeWriteMask.Historizing;
            result = result with { Value = UaVariant.FromUInt32((uint)mask) };
        }
        return result;
    }

    /// <summary>
    /// 验证写权限与当前值形状后在节点锁内提交，范围写不会丢失同节点的并发修改。
    /// </summary>
    public uint Write(UaDataValue value, DateTime timestamp, UaNumericRange? range = null)
    {
        return WriteCore(value, timestamp, range, null);
    }

    /// <summary>
    /// 协议写入使用地址空间的声明类型校验；先完成模型查询，再进入节点锁，保持删除和引用更新的锁序。
    /// </summary>
    internal uint Write(UaDataValue value, DateTime timestamp, UaAddressSpace addressSpace, UaNumericRange? range = null)
    {
        return WriteCore(value, timestamp, range, addressSpace);
    }

    /// <summary>只有显式安装业务委托的变量进入异步提交路径，普通值和标准元数据沿用同步写入。</summary>
    internal bool HasAsyncValueWriter => GetOptions(Volatile.Read(ref _metadata))?.ValueWriterAsync != null;

    /// <summary>
    /// 请求与业务输入分别冻结，锁外等待真实结果；成功后再次验证原节点声明、授权与取消再提交缓存。
    /// </summary>
    internal async ValueTask<uint> WriteValueAsync(WriteValue request, DateTime timestamp, UaAddressSpace addressSpace,
        UaAuthorizationContext? authorization, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var metadata = Volatile.Read(ref _metadata);
        var range = string.IsNullOrEmpty(request.IndexRange) ? null : UaNumericRange.Parse(request.IndexRange);
        var status = addressSpace.CheckValueWriteTarget(this, metadata, request.Value, range, authorization, cancellationToken);
        if (status != UaStatusCodes.Good) return status;
        var value = UaValueOperations.Clone(request.Value);
        var context = new UaValueWriteContext
        {
            NodeId = NodeId,
            Value = UaValueOperations.Clone(value),
            IndexRange = range,
            User = authorization?.User,
            State = ValueWriteState
        };
        status = ValidateValueWriteRange(value, range);
        if (status != UaStatusCodes.Good) return status;
        status = addressSpace.CheckValueWriteTarget(this, metadata, value, range, authorization, cancellationToken);
        if (status != UaStatusCodes.Good) return status;
        try
        {
            status = await GetOptions(metadata)!.ValueWriterAsync!(context, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (UaException exception)
        {
            status = exception.StatusCode;
        }
        catch (Exception)
        {
            status = UaStatusCodes.BadUnexpectedError;
        }
        cancellationToken.ThrowIfCancellationRequested();
        if ((status & UaStatusCodeMasks.Severity) != UaStatusCodes.Good) return status;
        var committed = addressSpace.CommitValueWrite(this, metadata, value, timestamp, range, authorization, cancellationToken);
        return committed == UaStatusCodes.Good ? status : committed;
    }

    /// <summary>
    /// 线上写入按目标属性选择权限，Value沿用原子数值路径，元数据先完整验证后在节点锁内独占发布。
    /// </summary>
    internal uint WriteAttribute(WriteValue request, DateTime timestamp, UaAddressSpace addressSpace, UaAuthorizationContext? authorization)
    {
        var attribute = request.AttributeId;
        if (attribute < UaAttributeIds.NodeId || attribute > UaAttributeIds.AccessLevelEx) return UaStatusCodes.BadAttributeIdInvalid;
        if (IsDeleted) return UaStatusCodes.BadNodeIdUnknown;
        var permission = attribute == UaAttributeIds.Value ? NodeClass == NodeClass.VariableType ? PermissionType.WriteAttribute : PermissionType.Write
            : attribute == UaAttributeIds.RolePermissions ? PermissionType.WriteRolePermissions
            : attribute == UaAttributeIds.Historizing ? PermissionType.WriteHistorizing : PermissionType.WriteAttribute;
        var status = authorization?.Check(this, permission) ?? UaStatusCodes.Good;
        if (status != UaStatusCodes.Good) return status;
        if (attribute == UaAttributeIds.Value)
            return WriteCore(request.Value, timestamp, string.IsNullOrEmpty(request.IndexRange) ? null : UaNumericRange.Parse(request.IndexRange), addressSpace, authorization);

        var mask = attribute switch
        {
            UaAttributeIds.RolePermissions => AttributeWriteMask.RolePermissions,
            UaAttributeIds.AccessRestrictions => AttributeWriteMask.AccessRestrictions,
            UaAttributeIds.Historizing when NodeClass == NodeClass.Variable => AttributeWriteMask.Historizing,
            UaAttributeIds.Description => AttributeWriteMask.Description,
            UaAttributeIds.BrowseName => AttributeWriteMask.BrowseName,
            UaAttributeIds.DisplayName => AttributeWriteMask.DisplayName,
            UaAttributeIds.ContainsNoLoops when NodeClass == NodeClass.View => AttributeWriteMask.ContainsNoLoops,
            UaAttributeIds.EventNotifier when NodeClass is NodeClass.Object or NodeClass.View => AttributeWriteMask.EventNotifier,
            UaAttributeIds.WriteMask => AttributeWriteMask.WriteMask,
            UaAttributeIds.UserWriteMask => AttributeWriteMask.UserWriteMask,
            UaAttributeIds.AccessLevel when NodeClass == NodeClass.Variable => AttributeWriteMask.AccessLevel,
            UaAttributeIds.AccessLevelEx when NodeClass == NodeClass.Variable => AttributeWriteMask.AccessLevelEx,
            UaAttributeIds.DataType when NodeClass is NodeClass.Variable or NodeClass.VariableType => AttributeWriteMask.DataType,
            UaAttributeIds.ValueRank when NodeClass is NodeClass.Variable or NodeClass.VariableType => AttributeWriteMask.ValueRank,
            UaAttributeIds.ArrayDimensions when NodeClass is NodeClass.Variable or NodeClass.VariableType => AttributeWriteMask.ArrayDimensions,
            UaAttributeIds.DataTypeDefinition when NodeClass == NodeClass.DataType => AttributeWriteMask.DataTypeDefinition,
            UaAttributeIds.UserAccessLevel when NodeClass == NodeClass.Variable => AttributeWriteMask.UserAccessLevel,
            UaAttributeIds.MinimumSamplingInterval when NodeClass == NodeClass.Variable => AttributeWriteMask.MinimumSamplingInterval,
            UaAttributeIds.IsAbstract when NodeClass is NodeClass.DataType or NodeClass.ObjectType or NodeClass.VariableType or NodeClass.ReferenceType
                => AttributeWriteMask.IsAbstract,
            UaAttributeIds.Symmetric when NodeClass == NodeClass.ReferenceType => AttributeWriteMask.Symmetric,
            UaAttributeIds.InverseName when NodeClass == NodeClass.ReferenceType => AttributeWriteMask.InverseName,
            UaAttributeIds.Executable when NodeClass == NodeClass.Method => AttributeWriteMask.Executable,
            UaAttributeIds.UserExecutable when NodeClass == NodeClass.Method => AttributeWriteMask.UserExecutable,
            _ => default
        };
        var snapshot = Volatile.Read(ref _metadata);
        status = CheckAttributeWriteMask(GetOptions(snapshot), mask);
        if (status != UaStatusCodes.Good) return status;
        if (!string.IsNullOrEmpty(request.IndexRange)) return UaStatusCodes.BadIndexRangeInvalid;
        var value = request.Value;
        if (value.StatusCode != UaStatusCodes.Good || value.SourceTimestamp is { } source && source != DateTime.MinValue
            || value.ServerTimestamp is { } server && server != DateTime.MinValue || value.SourcePicoseconds != 0 || value.ServerPicoseconds != 0)
            return UaStatusCodes.BadWriteNotSupported;
        if (value.Value is not { } variant) return UaStatusCodes.BadTypeMismatch;

        UaRolePermissions? roles = null;
        uint[]? dimensions = null;
        IUaEncodable? definition = null;
        UaExtensionObject encodedDefinition = default;
        status = attribute switch
        {
            UaAttributeIds.RolePermissions => DecodeRolePermissions(variant, out roles),
            UaAttributeIds.ArrayDimensions => DecodeArrayDimensions(variant, out dimensions),
            UaAttributeIds.DataTypeDefinition => DecodeDataTypeDefinition(variant, out definition, out encodedDefinition),
            _ => ValidateScalarAttribute(addressSpace, attribute, variant)
        };
        if (status != UaStatusCodes.Good) return status;

        lock (_valueGate)
        {
            if (IsDeleted) return UaStatusCodes.BadNodeIdUnknown;
            status = authorization?.Check(this, permission) ?? UaStatusCodes.Good;
            if (status != UaStatusCodes.Good) return status;
            var state = _metadata;
            var metadata = state as UaNodeMetadata;
            var options = GetOptions(state);
            status = CheckAttributeWriteMask(options, mask);
            if (status != UaStatusCodes.Good) return status;
            if (attribute is UaAttributeIds.DataType or UaAttributeIds.ValueRank or UaAttributeIds.ArrayDimensions)
            {
                status = addressSpace.ValidateVariableDeclaration(this,
                    attribute == UaAttributeIds.DataType ? (UaNodeId)variant.Value! : options?.DataTypeOverride ?? _dataType,
                    attribute == UaAttributeIds.ValueRank ? variant.GetInt32() : options?.ValueRankOverride ?? _valueRank,
                    attribute == UaAttributeIds.ArrayDimensions ? dimensions : options?.ArrayDimensions, _value.Value);
                if (status != UaStatusCodes.Good) return status;
            }
            if (attribute == UaAttributeIds.DataTypeDefinition)
            {
                status = addressSpace.ValidateDataTypeDefinition(this, definition);
                if (status != UaStatusCodes.Good) return status;
            }
            if (attribute == UaAttributeIds.IsAbstract && NodeClass == NodeClass.DataType && !variant.GetBoolean())
            {
                var existing = options?.DataTypeDefinitionOverride ?? (_dataTypeDefinition?.Value ?? default);
                status = addressSpace.ValidateDataTypeDefinition(this, existing.EncodingId.IsNull ? null : UaMessageEncoding.DecodeExtension(existing), false);
                if (status != UaStatusCodes.Good) return status;
            }
            if (roles != null) Volatile.Write(ref _rolePermissions, roles);
            else if (attribute is UaAttributeIds.BrowseName or UaAttributeIds.DisplayName or UaAttributeIds.Description)
            {
                if (attribute == UaAttributeIds.Description && options?.Description != null)
                    options = options with { Description = null };
                PublishMetadata(new UaNodeMetadata(options,
                    attribute == UaAttributeIds.BrowseName ? (UaQualifiedName)variant.Value! : metadata?.BrowseName ?? BrowseName,
                    attribute == UaAttributeIds.DisplayName ? (UaLocalizedText)variant.Value! : metadata?.DisplayName ?? DisplayName,
                    attribute == UaAttributeIds.Description ? (UaLocalizedText)variant.Value! : GetDescription(state)));
            }
            else
            {
                var current = options ?? new UaNodeOptions();
                var next = attribute switch
                {
                    UaAttributeIds.AccessRestrictions => current with
                    {
                        AccessRestrictions = variant.Type == UaBuiltInType.Null
                        ? null : (AccessRestrictionType)variant.GetUInt16()
                    },
                    UaAttributeIds.Historizing => current with { Historizing = variant.GetBoolean() },
                    UaAttributeIds.ContainsNoLoops => current with { ContainsNoLoops = variant.GetBoolean() },
                    UaAttributeIds.EventNotifier => current with { EventNotifierOverride = (EventNotifierType)variant.GetByte() },
                    UaAttributeIds.WriteMask => current with { WriteMask = variant.GetUInt32() },
                    UaAttributeIds.UserWriteMask => current with { UserWriteMask = variant.GetUInt32() },
                    UaAttributeIds.AccessLevel => current with { AccessLevel = (AccessLevelType)variant.GetByte() },
                    UaAttributeIds.AccessLevelEx => current with { AccessLevel = (AccessLevelType)variant.GetUInt32() },
                    UaAttributeIds.DataType => current with { DataTypeOverride = (UaNodeId)variant.Value! },
                    UaAttributeIds.ValueRank => current with { ValueRankOverride = variant.GetInt32() },
                    UaAttributeIds.ArrayDimensions => current with { ArrayDimensions = dimensions },
                    UaAttributeIds.DataTypeDefinition => current with { DataTypeDefinitionOverride = encodedDefinition },
                    UaAttributeIds.UserAccessLevel => current with { UserAccessLevel = (AccessLevelType)variant.GetByte() },
                    UaAttributeIds.MinimumSamplingInterval => current with { MinimumSamplingInterval = variant.GetDouble() },
                    UaAttributeIds.IsAbstract => current with { IsAbstract = variant.GetBoolean() },
                    UaAttributeIds.Symmetric => current with { Symmetric = variant.GetBoolean() },
                    UaAttributeIds.InverseName => current with { InverseName = (UaLocalizedText)variant.Value! },
                    UaAttributeIds.Executable => current with { Executable = variant.GetBoolean() },
                    UaAttributeIds.UserExecutable => current with { UserExecutable = variant.GetBoolean() },
                    _ => current
                };
                if (Method != null)
                {
                    if (attribute == UaAttributeIds.Executable) Method.Executable = variant.GetBoolean();
                    else if (attribute == UaAttributeIds.UserExecutable) Method.UserExecutable = variant.GetBoolean();
                }
                PublishMetadata(new UaNodeMetadata(next, metadata?.BrowseName ?? BrowseName,
                    metadata?.DisplayName ?? DisplayName, GetDescription(state)));
            }
        }
        return UaStatusCodes.Good;
    }

    /// <summary>角色数组先核对配额再解码，保留空权限集与未写入权限的区别。</summary>
    private static uint DecodeRolePermissions(in UaVariant variant, out UaRolePermissions? roles)
    {
        roles = null;
        if (variant.Type != UaBuiltInType.ExtensionObject || !variant.IsArray || variant.Dimensions is { Length: > 1 }
            || variant.Value != null && variant.Value is not UaExtensionObject[]) return UaStatusCodes.BadTypeMismatch;
        var encoded = variant.Value as UaExtensionObject[] ?? Array.Empty<UaExtensionObject>();
        if (encoded.Length > UaRolePermissions.MaximumRoles) return UaStatusCodes.BadEncodingLimitsExceeded;
        var declarations = new RolePermissionType[encoded.Length];
        for (var index = 0; index < declarations.Length; index++)
        {
            if (UaMessageEncoding.DecodeExtension(encoded[index]) is not RolePermissionType declaration) return UaStatusCodes.BadTypeMismatch;
            declarations[index] = declaration;
        }
        roles = new UaRolePermissions(declarations);
        return UaStatusCodes.Good;
    }

    /// <summary>复制请求中的维度数组，避免将调用方持有的可变数组直接发布到元数据。</summary>
    private static uint DecodeArrayDimensions(in UaVariant variant, out uint[]? dimensions)
    {
        dimensions = null;
        if (variant.Type != UaBuiltInType.UInt32 || !variant.IsArray || variant.Dimensions is { Length: > 1 }
            || variant.Value != null && variant.Value is not uint[]) return UaStatusCodes.BadTypeMismatch;
        dimensions = ((uint[]?)variant.Value)?.AsSpan().ToArray() ?? Array.Empty<uint>();
        return UaStatusCodes.Good;
    }

    /// <summary>空值可清除定义，结构和枚举则需同时保留校验用的声明与对外编码。</summary>
    private static uint DecodeDataTypeDefinition(in UaVariant variant, out IUaEncodable? definition, out UaExtensionObject encodedDefinition)
    {
        definition = null;
        encodedDefinition = default;
        if (variant.IsArray || variant.Dimensions != null) return UaStatusCodes.BadTypeMismatch;
        if (variant.Type == UaBuiltInType.Null) return UaStatusCodes.Good;
        if (variant.Type != UaBuiltInType.ExtensionObject || variant.Value is not UaExtensionObject body)
            return UaStatusCodes.BadTypeMismatch;
        if (body.EncodingId.IsNull) return body.Body == null ? UaStatusCodes.Good : UaStatusCodes.BadTypeMismatch;

        try { definition = UaMessageEncoding.DecodeExtension(body); }
        catch (UaException) { return UaStatusCodes.BadTypeMismatch; }
        if (definition is not (StructureDefinition or EnumDefinition)) return UaStatusCodes.BadTypeMismatch;
        encodedDefinition = UaMessageEncoding.EncodeExtension(definition);
        return UaStatusCodes.Good;
    }

    /// <summary>在取值锁外核对标量的协议类型和范围，写入权限与当前节点状态留到提交时复核。</summary>
    private static uint ValidateScalarAttribute(UaAddressSpace addressSpace, uint attribute, in UaVariant variant)
    {
        var expected = attribute switch
        {
            UaAttributeIds.AccessRestrictions => UaBuiltInType.UInt16,
            UaAttributeIds.Historizing or UaAttributeIds.IsAbstract or UaAttributeIds.Symmetric or UaAttributeIds.Executable or UaAttributeIds.UserExecutable
                or UaAttributeIds.ContainsNoLoops
                => UaBuiltInType.Boolean,
            UaAttributeIds.Description or UaAttributeIds.InverseName or UaAttributeIds.DisplayName => UaBuiltInType.LocalizedText,
            UaAttributeIds.BrowseName => UaBuiltInType.QualifiedName,
            UaAttributeIds.DataType => UaBuiltInType.NodeId,
            UaAttributeIds.ValueRank => UaBuiltInType.Int32,
            UaAttributeIds.AccessLevel or UaAttributeIds.UserAccessLevel or UaAttributeIds.EventNotifier => UaBuiltInType.Byte,
            UaAttributeIds.MinimumSamplingInterval => UaBuiltInType.Double,
            _ => UaBuiltInType.UInt32
        };
        var clearRestrictions = attribute == UaAttributeIds.AccessRestrictions && variant.Type == UaBuiltInType.Null;
        if ((!clearRestrictions && variant.Type != expected) || variant.IsArray || variant.Dimensions != null) return UaStatusCodes.BadTypeMismatch;
        if (attribute == UaAttributeIds.AccessRestrictions && !clearRestrictions)
            UaAuthorizationPolicy.ValidateRestrictions((AccessRestrictionType)variant.GetUInt16());
        if (attribute == UaAttributeIds.MinimumSamplingInterval && !ValidMinimumSamplingInterval(variant.GetDouble())) return UaStatusCodes.BadOutOfRange;
        if (attribute is UaAttributeIds.AccessLevel or UaAttributeIds.UserAccessLevel && ((AccessLevelType)variant.GetByte() & ~SupportedAccessLevels) != 0)
            return UaStatusCodes.BadOutOfRange;
        if (attribute == UaAttributeIds.AccessLevelEx && (variant.GetUInt32() & ~(uint)SupportedAccessLevels) != 0)
            return UaStatusCodes.BadNotSupported;
        if (attribute == UaAttributeIds.EventNotifier && ((EventNotifierType)variant.GetByte()
            & ~(EventNotifierType.SubscribeToEvents | EventNotifierType.HistoryRead | EventNotifierType.HistoryWrite)) != 0)
            return UaStatusCodes.BadOutOfRange;
        if (attribute == UaAttributeIds.BrowseName && !addressSpace.IsValidBrowseName((UaQualifiedName)variant.Value!))
            return UaStatusCodes.BadBrowseNameInvalid;
        return UaStatusCodes.Good;
    }

    /// <summary>
    /// 采样能力不能为NaN、无穷或任意其它负数，构造与协议修改共用同一标准合同。
    /// </summary>
    private static bool ValidMinimumSamplingInterval(double value)
        => double.IsFinite(value) && (value >= 0 || value == IndeterminateSamplingInterval);

    /// <summary>
    /// 读取依赖在采样、队列交付和缓存重传前复查同一静态能力快照，不构造DataValue或复制正文。
    /// </summary>
    internal uint CheckReadAccess(PermissionType permission)
    {
        if (IsDeleted) return UaStatusCodes.BadNodeIdUnknown;
        if (NodeClass != NodeClass.Variable) return UaStatusCodes.Good;
        var options = GetOptions(Volatile.Read(ref _metadata));
        var access = options?.AccessLevel ?? _defaultAccessLevel;
        var user = access & (options?.UserAccessLevel ?? access);
        if ((permission & PermissionType.Read) != 0)
        {
            if ((access & AccessLevelType.CurrentRead) == 0) return UaStatusCodes.BadNotReadable;
            if ((user & AccessLevelType.CurrentRead) == 0) return UaStatusCodes.BadUserAccessDenied;
        }
        if ((permission & PermissionType.ReadHistory) != 0 && (user & AccessLevelType.HistoryRead) == 0)
            return UaStatusCodes.BadUserAccessDenied;
        return UaStatusCodes.Good;
    }

    /// <summary>
    /// 服务器总体掩码和当前静态用户掩码分别拒绝，动态角色检查在发布前再次执行。
    /// </summary>
    private static uint CheckAttributeWriteMask(UaNodeOptions? metadata, AttributeWriteMask mask)
    {
        if (mask == default || ((AttributeWriteMask)(metadata?.WriteMask ?? 0) & mask) == 0) return UaStatusCodes.BadNotWritable;
        return ((AttributeWriteMask)(metadata?.UserWriteMask ?? 0) & mask) == 0 ? UaStatusCodes.BadUserAccessDenied : UaStatusCodes.Good;
    }

    /// <summary>
    /// 地址空间持有模型锁时校验所有者更新，在同一值锁内发布声明及可选独占值，失败不改变原状态。
    /// </summary>
    internal uint UpdateMetadata(in UaNodeMetadataUpdate update, UaDataValue? value, UaAddressSpace addressSpace,
        CancellationToken cancellationToken, out bool changed, out bool declarationChanged)
    {
        changed = declarationChanged = false;
        if (NodeClass is not (NodeClass.Variable or NodeClass.VariableType)
            && (update.DataType.HasValue || update.ValueRank.HasValue || update.ArrayDimensions != null || value.HasValue)
            || NodeClass != NodeClass.Variable && (update.AccessLevel.HasValue || update.UserAccessLevel.HasValue)
            || NodeClass is not (NodeClass.Object or NodeClass.View) && update.EventNotifier.HasValue)
            return UaStatusCodes.BadAttributeIdInvalid;
        if (update.BrowseName is { } browseName && !addressSpace.IsValidBrowseName(browseName))
            return UaStatusCodes.BadBrowseNameInvalid;
        if ((update.AccessLevel.GetValueOrDefault() & ~SupportedAccessLevels) != 0
            || (update.UserAccessLevel.GetValueOrDefault() & ~SupportedAccessLevels) != 0
            || (update.EventNotifier.GetValueOrDefault()
                & ~(EventNotifierType.SubscribeToEvents | EventNotifierType.HistoryRead | EventNotifierType.HistoryWrite)) != 0)
            return UaStatusCodes.BadOutOfRange;

        lock (_valueGate)
        {
            if (IsDeleted) return UaStatusCodes.BadNodeIdUnknown;
            cancellationToken.ThrowIfCancellationRequested();
            var state = _metadata;
            var current = state as UaNodeMetadata;
            var options = GetOptions(state);
            if ((options?.ValueReader != null || options?.ContextValueReader != null)
                && (update.DataType.HasValue || update.ValueRank.HasValue || update.ArrayDimensions != null || value.HasValue))
                return UaStatusCodes.BadNotSupported;
            var dataType = update.DataType ?? options?.DataTypeOverride ?? _dataType;
            var rank = update.ValueRank ?? options?.ValueRankOverride ?? _valueRank;
            var dimensions = update.ArrayDimensions ?? options?.ArrayDimensions;
            if (update.DataType.HasValue || update.ValueRank.HasValue || update.ArrayDimensions != null || value.HasValue)
            {
                var status = addressSpace.ValidateVariableDeclaration(this, dataType, rank, dimensions,
                    value.HasValue ? value.Value.Value : _value.Value);
                if (status != UaStatusCodes.Good) return status;
            }
            declarationChanged = dataType != (options?.DataTypeOverride ?? _dataType)
                || rank != (options?.ValueRankOverride ?? _valueRank)
                || !(dimensions ?? Array.Empty<uint>()).AsSpan().SequenceEqual(options?.ArrayDimensions ?? Array.Empty<uint>());
            var optionsChanged = declarationChanged
                || update.AccessLevel is { } access && access != (options?.AccessLevel ?? _defaultAccessLevel)
                || update.UserAccessLevel.HasValue && update.UserAccessLevel != options?.UserAccessLevel
                || update.EventNotifier is { } notifier && notifier != (options?.EventNotifierOverride ?? _eventNotifier);
            changed = optionsChanged
                || update.BrowseName is { } name && name != (current?.BrowseName ?? BrowseName)
                || update.DisplayName is { } display && display != (current?.DisplayName ?? DisplayName)
                || update.Description.HasValue && update.Description != GetDescription(state);
            var nextOptions = optionsChanged ? (options ?? new UaNodeOptions()) with
            {
                DataTypeOverride = update.DataType ?? options?.DataTypeOverride,
                ValueRankOverride = update.ValueRank ?? options?.ValueRankOverride,
                ArrayDimensions = dimensions,
                AccessLevel = update.AccessLevel ?? options?.AccessLevel,
                UserAccessLevel = update.UserAccessLevel ?? options?.UserAccessLevel,
                EventNotifierOverride = update.EventNotifier ?? options?.EventNotifierOverride,
                Description = null
            } : changed && update.Description.HasValue && options?.Description != null
                ? options with { Description = null } : options;
            var next = changed ? new UaNodeMetadata(nextOptions,
                update.BrowseName ?? current?.BrowseName ?? BrowseName,
                update.DisplayName ?? current?.DisplayName ?? DisplayName,
                update.Description ?? GetDescription(state)) : current;
            cancellationToken.ThrowIfCancellationRequested();
            if (value is { } replacement) _value = replacement;
            if (changed) PublishMetadata(next!);
            return UaStatusCodes.Good;
        }
    }

    /// <summary>
    /// 共用写权限、范围合并和原子提交，独立节点保留旧值标签保护，已安装模型按数据类型声明验证。
    /// </summary>
    private uint WriteCore(UaDataValue value, DateTime timestamp, UaNumericRange? range, UaAddressSpace? addressSpace, UaAuthorizationContext? authorization = null)
    {
        while (true)
        {
            var metadata = Volatile.Read(ref _metadata);
            var status = ValidateValueWrite(value, metadata, range, addressSpace);
            if (status != UaStatusCodes.Good) return status;
            var options = GetOptions(metadata);
            if (options?.ValueWriterAsync != null) return UaStatusCodes.BadWriteNotSupported;

            if (options?.ContextValueWriter != null || options?.ValueWriter != null)
            {
                if (range != null) return UaStatusCodes.BadIndexRangeInvalid;
                var candidate = UaValueOperations.Clone(value.Value!.Value);
                return options.ContextValueWriter != null ? options.ContextValueWriter(candidate, authorization) : options.ValueWriter!(candidate);
            }

            var committed = TryCommitValue(value, timestamp, range, metadata, addressSpace == null, default);
            if (committed.HasValue) return committed.Value;
        }
    }

    /// <summary>同步写入和异步业务准备共用值、品质、选区及当前声明校验，模型查询在节点锁外完成。</summary>
    internal uint ValidateValueWrite(UaDataValue value, IUaNodeState? metadata, UaNumericRange? range, UaAddressSpace? addressSpace)
    {
        if (IsDeleted) return UaStatusCodes.BadNodeIdUnknown;
        var options = GetOptions(metadata);
        var access = ValidateValueWriteAccess(value, options);
        if (access != UaStatusCodes.Good) return access;
        if (NodeClass == NodeClass.VariableType && range != null) return UaStatusCodes.BadWriteNotSupported;
        if (value.Value == null) return UaStatusCodes.BadTypeMismatch;
        if (addressSpace != null && !addressSpace.MatchesValue(value.Value.Value, options?.DataTypeOverride ?? _dataType,
            options?.ValueRankOverride ?? _valueRank, options?.ArrayDimensions, 0))
            return UaStatusCodes.BadTypeMismatch;
        return UaStatusCodes.Good;
    }

    /// <summary>原声明快照被替换后不重复外部业务写入，由调用方报告本次异步提交已失去模型资格。</summary>
    internal bool HasValueWriteSnapshot(IUaNodeState? metadata) => ReferenceEquals(metadata, Volatile.Read(ref _metadata));

    /// <summary>业务执行前验证选区和当前数组形状，真正提交仍合并最新值以保留其他选区的并发更新。</summary>
    private uint ValidateValueWriteRange(UaDataValue value, UaNumericRange? range)
    {
        if (range == null) return UaStatusCodes.Good;
        lock (_valueGate)
        {
            if (IsDeleted) return UaStatusCodes.BadNodeIdUnknown;
            if (_value.Value is not { } previous) return UaStatusCodes.BadIndexRangeNoData;
            try { _ = range.Replace(previous, value.Value!.Value); }
            catch (UaException exception) { return exception.StatusCode; }
            return UaStatusCodes.Good;
        }
    }

    /// <summary>
    /// 在值锁内合并最新选区并发布；空结果仅表示元数据发生变化，同步调用可以重新验证，异步业务不可重放。
    /// </summary>
    internal uint? TryCommitValue(UaDataValue value, DateTime timestamp, UaNumericRange? range, IUaNodeState? metadata,
        bool checkStoredType, CancellationToken cancellationToken)
    {
        lock (_valueGate)
        {
            if (IsDeleted) return UaStatusCodes.BadNodeIdUnknown;
            if (!ReferenceEquals(metadata, _metadata)) return null;
            if (checkStoredType && _value.Value is { Type: not UaBuiltInType.Null } current
                && (current.Type != value.Value!.Value.Type || current.IsArray != value.Value.Value.IsArray))
                return UaStatusCodes.BadTypeMismatch;
            if (range != null)
            {
                if (_value.Value is not { } previous) return UaStatusCodes.BadIndexRangeNoData;
                try { value = value with { Value = range.Replace(previous, value.Value!.Value) }; }
                catch (UaException exception) { return exception.StatusCode; }
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (NodeClass == NodeClass.VariableType)
                _value = new UaDataValue(UaValueOperations.Clone(value.Value!.Value));
            else
                _value = value with
                {
                    SourceTimestamp = value.SourceTimestamp is { } source && source != DateTime.MinValue ? source : timestamp,
                    ServerTimestamp = timestamp
                };
            return UaStatusCodes.Good;
        }
    }

    /// <summary>
    /// 按同一元数据快照检查值、品质和时标能力，等待提交期间属性变更时重新验证，普通写入不重复解析配置。
    /// </summary>
    private uint ValidateValueWriteAccess(UaDataValue value, UaNodeOptions? metadata)
    {
        if (value.ServerTimestamp is { } server && server != DateTime.MinValue) return UaStatusCodes.BadWriteNotSupported;
        if (NodeClass == NodeClass.VariableType) return CheckAttributeWriteMask(metadata, AttributeWriteMask.ValueForVariableType);
        var access = metadata?.AccessLevel ?? _defaultAccessLevel;
        var user = access & (metadata?.UserAccessLevel ?? access);
        if (NodeClass != NodeClass.Variable || (access & AccessLevelType.CurrentWrite) == 0) return UaStatusCodes.BadNotWritable;
        if ((user & AccessLevelType.CurrentWrite) == 0) return UaStatusCodes.BadUserAccessDenied;
        if ((value.StatusCode & UaStatusCodeMasks.CodeBits) != UaStatusCodes.Good)
        {
            if ((access & AccessLevelType.StatusWrite) == 0) return UaStatusCodes.BadWriteNotSupported;
            if ((user & AccessLevelType.StatusWrite) == 0) return UaStatusCodes.BadUserAccessDenied;
        }
        if (value.SourceTimestamp is { } source && source != DateTime.MinValue)
        {
            if ((access & AccessLevelType.TimestampWrite) == 0) return UaStatusCodes.BadWriteNotSupported;
            if ((user & AccessLevelType.TimestampWrite) == 0) return UaStatusCodes.BadUserAccessDenied;
        }
        return UaStatusCodes.Good;
    }

    /// <summary>
    /// 已失败的数据值保留原状态，范围错误仅影响本属性的读取结果。
    /// </summary>
    internal static UaDataValue ApplyRange(UaDataValue value, UaNumericRange? range)
    {
        if (range == null || (value.StatusCode & UaStatusCodeMasks.BadSeverity) != 0)
        {
            return value;
        }

        if (value.Value is not { } variant)
        {
            return value with { StatusCode = UaStatusCodes.BadIndexRangeNoData };
        }

        try
        {
            return value with { Value = range.Read(variant) };
        }
        catch (UaException exception)
        {
            return value with
            {
                Value = null,
                StatusCode = exception.StatusCode
            };
        }
    }

    /// <summary>
    /// 业务侧发布值时不套用协议写权限，类型与数据所有权由业务持有者维护。
    /// </summary>
    public void UpdateValue(UaDataValue value)
    {
        lock (_valueGate)
        {
            _value = value;
        }
    }

    /// <summary>业务class或JSON按显式绑定建立真正类型的变量，转换全部成功后才创建节点，不隐式安装XML模型。</summary>
    public static UaNode CreateVariable<T>(UaNodeId nodeId, UaQualifiedName browseName, UaLocalizedText displayName,
        T initialValue, UaNodeValueBinding<T> binding, bool writable = false, UaNodeOptions? options = null, UaEncodingLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(binding);
        var value = binding.Encode(initialValue, limits);
        return new(nodeId, NodeClass.Variable, browseName, displayName, binding.DataTypeId, new(value), writable,
            binding.ValueRank, UaNodeIds.BaseDataVariableType, options: options);
    }

    /// <summary>先完成独占转换，再在节点值锁内核对当前声明并发布；错误正文、旧类型和已退役节点均保留原值。</summary>
    public void UpdateValue<T>(T value, UaNodeValueBinding<T> binding, UaEncodingLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(binding);
        var encoded = binding.Encode(value, limits);
        lock (_valueGate)
        {
            if (IsDeleted) throw new UaException(UaStatusCodes.BadNodeIdUnknown, "The bound variable was removed.");
            if (NodeClass != NodeClass.Variable || DataType != binding.DataTypeId || ValueRank != binding.ValueRank)
                throw new UaException(UaStatusCodes.BadTypeMismatch, "The binding does not match the current variable declaration.");
            _value = new(encoded);
        }
    }

    /// <summary>
    /// 标准版本属性在同一值锁内读取并推进，非数值版本重新建立计数且保留不透明字符串合同。
    /// </summary>
    internal void AdvanceNodeVersion(DateTime timestamp)
    {
        lock (_valueGate)
        {
            _ = ulong.TryParse(_value.Value?.Value as string, NumberStyles.None, CultureInfo.InvariantCulture, out var current);
            var next = current == ulong.MaxValue ? 1 : current + 1;
            _value = new UaDataValue(new UaVariant(UaBuiltInType.String, next.ToString(CultureInfo.InvariantCulture)),
                SourceTimestamp: timestamp, ServerTimestamp: timestamp);
        }
    }
}
