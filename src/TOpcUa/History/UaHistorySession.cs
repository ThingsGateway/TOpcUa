using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>
/// 一个已激活会话的历史服务与游标所有者，provider 生命周期仍由独立宿主管理。
/// </summary>
internal sealed class UaHistorySession : IDisposable
{
    /// <summary>
    /// 只保护本会话索引和预算，provider I/O 不在此锁内执行。
    /// </summary>
    private readonly object _gate = new();

    /// <summary>
    /// 当前服务器的地址空间、时间和配置，状态不会跨服务器共享。
    /// </summary>
    private readonly UaServer _server;
    /// <summary>
    /// 固定本次激活的身份代次，旧代退休后在途provider结果不能交付给新身份。
    /// </summary>
    private readonly UaAuthorizationContext? _authorization;

    /// <summary>无会话调用仅允许本次完整历史结果，不能向客户端发出没有Session所有者的游标。</summary>
    private readonly bool _allowContinuationPoints;

    /// <summary>
    /// 历史响应复用普通 Read 的实际 DataEncoding 转换。
    /// </summary>
    private readonly Func<UaDataValue, uint, UaQualifiedName, UaDataValue> _encode;

    /// <summary>
    /// 仅空闲游标持有可消费的 Token，在途页不接受重复消费。
    /// </summary>
    private readonly Dictionary<Guid, UaHistoryContinuation> _tokens = new();

    /// <summary>
    /// 打开中、读取中和空闲游标共同占用名额，慢 provider 不能绕过配额。
    /// </summary>
    private readonly HashSet<UaHistoryContinuation> _leases = new();

    /// <summary>
    /// 已准入快照的累计保守字节数，退出时准确归还。
    /// </summary>
    private long _retainedBytes;

    /// <summary>
    /// 会话关闭后拒绝发布迟到结果，在途 provider 完成后自行释放。
    /// </summary>
    private bool _disposed;

    /// <summary>
    /// 首次历史调用时固定依赖，不启动后台清理线程或定时器。
    /// </summary>
    internal UaHistorySession(UaServer server, Func<UaDataValue, uint, UaQualifiedName, UaDataValue> encode,
        UaAuthorizationContext? authorization = null, bool allowContinuationPoints = true)
    {
        _server = server;
        _authorization = authorization;
        _allowContinuationPoints = allowContinuationPoints;
        _encode = encode;
        server.HistoryOptions.Validate();
    }

    /// <summary>
    /// 各节点分别交付状态和正文，取消保持服务级取消，失败不会伪装为空历史成功。
    /// </summary>
    internal async ValueTask<HistoryReadResponse> ReadAsync(HistoryReadRequest request, CancellationToken cancellationToken)
    {
        if (request.TimestampsToReturn is not (TimestampsToReturn.Source or TimestampsToReturn.Server or TimestampsToReturn.Both or TimestampsToReturn.Neither))
            throw new UaException(UaStatusCodes.BadTimestampsToReturnInvalid, "HistoryRead has an invalid timestamp selection.");
        var details = request.ReleaseContinuationPoints ? new HistoryReadDetails()
            : UaMessageEncoding.DecodeExtension(request.HistoryReadDetails) as HistoryReadDetails
                ?? throw new UaException(UaStatusCodes.BadHistoryOperationInvalid, "HistoryRead details have an invalid encoding identity.");
        if (request.TimestampsToReturn == TimestampsToReturn.Neither && details is not ReadEventDetails && !request.ReleaseContinuationPoints)
            throw new UaException(UaStatusCodes.BadTimestampsToReturnInvalid, "Data history requires source, server or both timestamps.");
        if (details is ReadProcessedDetails processed && processed.AggregateType?.Length != request.NodesToRead!.Length)
            throw new UaException(UaStatusCodes.BadAggregateListMismatch, "The aggregate function list must match the history node list.");
        if (!request.ReleaseContinuationPoints && _server.HistoryStore is IUaHistoryRequestValidator validator)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
                if (_disposed) throw new UaException(UaStatusCodes.BadSessionClosed, "The history session has closed.");
            foreach (var item in request.NodesToRead!)
                if (item.ContinuationPoint is not { Length: > 0 })
                {
                    await validator.ValidateReadAsync(details, cancellationToken).ConfigureAwait(false);
                    break;
                }
            cancellationToken.ThrowIfCancellationRequested();
        }
        var results = new HistoryReadResult[request.NodesToRead!.Length];
        var exceedsAtTimeBudget = CheckAtTimeBudget(request, details, results, cancellationToken);
        for (var index = 0; index < results.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
                if (_disposed) throw new UaException(UaStatusCodes.BadSessionClosed, "The history session has closed.");
            try
            {
                if (exceedsAtTimeBudget && results[index] == null)
                {
                    try
                    {
                        ValidateNode(request.NodesToRead[index].NodeId, AccessLevelType.HistoryRead);
                        cancellationToken.ThrowIfCancellationRequested();
                        results[index] = new HistoryReadResult { StatusCode = UaStatusCodes.BadTooManyOperations };
                        continue;
                    }
                    catch (UaException exception)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        results[index] = new HistoryReadResult { StatusCode = exception.StatusCode };
                    }
                }
                if (results[index] != null && request.NodesToRead[index].ContinuationPoint is not { Length: > 0 }) continue;
                var selected = details is ReadProcessedDetails processing ? new ReadProcessedDetails
                {
                    StartTime = processing.StartTime,
                    EndTime = processing.EndTime,
                    ProcessingInterval = processing.ProcessingInterval,
                    AggregateType = new[] { processing.AggregateType![index] },
                    AggregateConfiguration = processing.AggregateConfiguration
                } : details;
                results[index] = await ReadOneAsync(request.NodesToRead[index], selected, request.TimestampsToReturn,
                    request.ReleaseContinuationPoints, results[index], cancellationToken).ConfigureAwait(false);
            }
            catch (UaException exception)
            {
                results[index] = new HistoryReadResult { StatusCode = exception.StatusCode };
            }
        }
        return new HistoryReadResponse { Results = results };
    }

    /// <summary>
    /// 仅在全部节点可能超量时固定有效项集合；失败项保留原状态，成功项在实际读取前仍复核当前权限。
    /// </summary>
    private bool CheckAtTimeBudget(HistoryReadRequest request, HistoryReadDetails details,
        HistoryReadResult[] results, CancellationToken cancellationToken)
    {
        var maximum = _server.HistoryOptions.MaximumAtTimeValuesPerRequest;
        if (request.ReleaseContinuationPoints || maximum == 0 || details is not ReadAtTimeDetails atTime) return false;
        var times = atTime.ReqTimes?.Length ?? 0;
        if (times != 0 && (long)times * results.Length <= maximum) return false;
        var accepted = 0;
        for (var index = 0; index < results.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
                if (_disposed) throw new UaException(UaStatusCodes.BadSessionClosed, "The history session has closed.");
            try
            {
                ValidateNode(request.NodesToRead![index].NodeId, AccessLevelType.HistoryRead);
                accepted++;
            }
            catch (UaException exception)
            {
                results[index] = new HistoryReadResult { StatusCode = exception.StatusCode };
            }
        }
        return accepted != 0 && (times == 0 || (long)accepted * times > maximum);
    }

    /// <summary>
    /// 先校验节点和 Token 绑定，再取独占页；固定准入拒绝仍消费并释放所属旧游标，完整编码成功后才公布后继 Token。
    /// </summary>
    private async ValueTask<HistoryReadResult> ReadOneAsync(HistoryReadValueId item, HistoryReadDetails details,
        TimestampsToReturn timestamps, bool release, HistoryReadResult? admissionFailure, CancellationToken cancellationToken)
    {
        UaHistoryContinuation lease;
        lock (_gate)
        {
            if (_disposed) throw new UaException(UaStatusCodes.BadSessionClosed, "The history session has closed.");
            Prune();
            if (item.ContinuationPoint is { Length: > 0 } token)
            {
                const string invalidContinuation = "The history continuation does not belong to this read.";
                if (token.Length != 16)
                    throw new UaException(UaStatusCodes.BadContinuationPointInvalid, invalidContinuation);
                var key = new Guid(token);
                if (!_tokens.TryGetValue(key, out lease!)
                    || lease.Node.NodeId != item.NodeId || lease.IndexRange != item.IndexRange
                    || !lease.DataEncoding.Equals(item.DataEncoding) || lease.Timestamps != timestamps)
                    throw new UaException(UaStatusCodes.BadContinuationPointInvalid, invalidContinuation);
                _tokens.Remove(key);
                if (release)
                {
                    Release(lease);
                    return new HistoryReadResult();
                }
                if (lease.Node.IsDeleted || !_server.AddressSpace.TryGetNode(item.NodeId, out var current) || !ReferenceEquals(current, lease.Node)
                    || lease.SourceNode is { } source && (source.IsDeleted || !_server.AddressSpace.TryGetNode(source.NodeId, out var currentSource)
                        || !ReferenceEquals(source, currentSource)))
                {
                    Release(lease);
                    throw new UaException(UaStatusCodes.BadContinuationPointInvalid, "The history source instance has been removed.");
                }
            }
            else
            {
                if (release) return new HistoryReadResult();
                var isEvent = details is ReadEventDetails;
                var node = ValidateNode(item.NodeId, AccessLevelType.HistoryRead, isEvent);
                if (_server.HistoryStore == null)
                    throw new UaException(UaStatusCodes.BadHistoryOperationUnsupported, "No history provider is configured.");
                if (_leases.Count >= _server.HistoryOptions.MaximumContinuationPoints)
                    throw new UaException(UaStatusCodes.BadNoContinuationPoints, "The history cursor capacity is exhausted.");
                var requested = details switch { ReadRawModifiedDetails raw => raw.NumValuesPerNode, ReadEventDetails events => events.NumValuesPerNode, _ => 0u };
                var providerLimit = isEvent ? _server.HistoryCapabilities?.MaxReturnEventValues ?? 0 : _server.HistoryCapabilities?.MaxReturnDataValues ?? 0;
                var maximum = details is ReadAtTimeDetails && _server.HistoryOptions.AtTimePageSize > 0
                    ? (uint)_server.HistoryOptions.AtTimePageSize
                    : UaServerCapabilitiesModel.PageLimit(_server.HistoryOptions.PageSize, providerLimit);
                lease = new UaHistoryContinuation
                {
                    Node = node,
                    IsEvent = isEvent,
                    IndexRange = item.IndexRange,
                    DataEncoding = item.DataEncoding,
                    Timestamps = timestamps,
                    PageSize = (int)(requested == 0 ? maximum : Math.Min(requested, maximum))
                };
                _leases.Add(lease);
            }
        }
        var keep = false;
        try
        {
            if (admissionFailure != null) return admissionFailure;
            ValidateLease(lease);
            if (lease.IsEvent && (!string.IsNullOrEmpty(item.IndexRange) || !string.IsNullOrEmpty(item.DataEncoding.Name)))
                throw new UaException(UaStatusCodes.BadHistoryOperationInvalid, "Event history applies ranges through select clauses and has no data encoding override.");
            var range = UaNumericRange.Parse(item.IndexRange);
            if (lease.Reader == null)
            {
                var parent = lease.IsEvent ? null : AnnotationParent(lease.Node);
                if (parent != null)
                {
                    ValidateNode(parent.NodeId, AccessLevelType.HistoryRead);
                    lease.SourceNode = parent;
                }
                var reader = lease.IsEvent
                    ? await (_server.HistoryStore as IUaEventHistoryStore
                        ?? throw new UaException(UaStatusCodes.BadHistoryOperationUnsupported, "The history provider does not support event reads."))
                        .OpenEventReaderAsync(item.NodeId, (ReadEventDetails)details, _server.AddressSpace, cancellationToken).ConfigureAwait(false)
                    : parent != null || details is ReadAnnotationDataDetails
                    ? await (_server.HistoryStore as IUaAnnotationHistoryStore
                        ?? throw new UaException(UaStatusCodes.BadHistoryOperationUnsupported, "The history provider does not support annotations."))
                        .OpenAnnotationReaderAsync(parent?.NodeId ?? item.NodeId, details, cancellationToken).ConfigureAwait(false)
                    : await _server.HistoryStore!.OpenReaderAsync(item.NodeId, details, cancellationToken).ConfigureAwait(false);
                lease.Reader = reader;
                ValidateLease(lease);
                var bytes = reader.RetainedBytes;
                lock (_gate)
                {
                    if (_disposed || bytes < 0 || bytes > _server.HistoryOptions.MaximumRetainedBytesPerSession - _retainedBytes)
                        throw new UaException(_disposed ? UaStatusCodes.BadSessionClosed : UaStatusCodes.BadNoContinuationPoints,
                            "The history snapshot cannot be retained by this session.");
                    lease.RetainedBytes = bytes;
                    _retainedBytes += bytes;
                }
            }
            UaExtensionObject encoded;
            int count;
            bool hasMore;
            if (lease.Reader is UaEventHistoryReader storedEvents) storedEvents.Authorization = _authorization;
            else if (lease.Reader is UaExternalEventHistoryReader externalEvents) externalEvents.Authorization = _authorization;
            if (lease.IsEvent && lease.Reader is UaEventHistoryReader eventReader)
            {
                (encoded, count, hasMore) = eventReader.ReadEncoded(lease.PageSize, cancellationToken);
                ValidateLease(lease);
                ValidateContinuation(hasMore);
            }
            else if (!lease.IsEvent && lease.Reader is UaMemoryHistoryReader memoryReader)
            {
                (encoded, count, hasMore) = memoryReader.ReadEncoded(lease.PageSize,
                    (Session: this, Range: range, Item: item, Timestamps: timestamps),
                    static (state, value) => state.Session.ApplyReadOptions(value, state.Range, state.Item, state.Timestamps), cancellationToken);
                ValidateLease(lease);
                ValidateContinuation(hasMore);
            }
            else
            {
                var page = await lease.Reader.ReadAsync(lease.PageSize, cancellationToken).ConfigureAwait(false);
                ValidateLease(lease);
                count = page.Events?.Length ?? page.DataValues?.Length ?? -1;
                hasMore = page.HasMore;
                if (page.DataValues == null || lease.IsEvent != (page.Events != null) || lease.IsEvent && page.DataValues.Length != 0
                    || count > lease.PageSize || count == 0 && hasMore
                        && lease.Reader is not UaExternalEventHistoryReader { PreserveSourcePages: true }
                    || page.ModificationInfos != null && page.ModificationInfos.Length != count)
                    throw new UaException(UaStatusCodes.BadUnexpectedError, "The history provider returned an invalid page.");
                ValidateContinuation(hasMore);
                for (var index = 0; index < page.DataValues.Length; index++)
                    page.DataValues[index] = ApplyReadOptions(page.DataValues[index], range, item, timestamps);
                IUaEncodable body = page.Events is { } events
                    ? page.ModificationInfos == null ? new HistoryEvent { Events = events }
                        : new HistoryModifiedEvent { Events = events, ModificationInfos = page.ModificationInfos }
                    : page.ModificationInfos == null ? new HistoryData { DataValues = page.DataValues }
                        : new HistoryModifiedData { DataValues = page.DataValues, ModificationInfos = page.ModificationInfos };
                encoded = UaMessageEncoding.EncodeExtension(body);
            }
            lock (_gate)
            {
                if (_disposed) throw new UaException(UaStatusCodes.BadSessionClosed, "The history session has closed.");
                ValidateLease(lease);
                byte[]? next = null;
                if (hasMore)
                {
                    var token = Guid.NewGuid();
                    lease.LastAccess = _server.TimeProvider.GetTimestamp();
                    _tokens.Add(token, lease);
                    next = token.ToByteArray();
                    keep = true;
                }
                return new HistoryReadResult
                {
                    HistoryData = encoded,
                    ContinuationPoint = next,
                    StatusCode = count == 0 && !hasMore ? UaStatusCodes.GoodNoData : UaStatusCodes.Good
                };
            }
        }
        finally
        {
            if (!keep)
                lock (_gate) Release(lease);
        }
    }

    /// <summary>
    /// 内建编码页与外部独占页共用范围、数据编码和时标规则，逐值转换错误保留为该值的状态码。
    /// </summary>
    private UaDataValue ApplyReadOptions(UaDataValue value, UaNumericRange range, HistoryReadValueId item, TimestampsToReturn timestamps)
    {
        try
        {
            if (value.Value is { } variant && !string.IsNullOrEmpty(item.IndexRange))
                value = value with { Value = range.Read(variant) };
            value = _encode(value, UaAttributeIds.Value, item.DataEncoding);
        }
        catch (UaException exception)
        {
            value = value with { Value = null, StatusCode = exception.StatusCode };
        }
        if (timestamps == TimestampsToReturn.Source) value = value with { ServerTimestamp = null, ServerPicoseconds = 0 };
        if (timestamps == TimestampsToReturn.Server) value = value with { SourceTimestamp = null, SourcePicoseconds = 0 };
        return value;
    }

    /// <summary>
    /// 无会话请求只能交付完整结果，内存编码路径和自定义provider共用同一续点准入规则。
    /// </summary>
    private void ValidateContinuation(bool hasMore)
    {
        if (hasMore && !_allowContinuationPoints)
            throw new UaException(UaStatusCodes.BadNoContinuationPoints, "A sessionless history request cannot retain a continuation point.");
    }

    /// <summary>
    /// 按节点总体与静态用户权限求交，未知和未授权节点不会进入 provider。
    /// </summary>
    private UaNode ValidateNode(UaNodeId id, AccessLevelType access, bool events = false,
        PermissionType permission = PermissionType.ReadHistory)
    {
        if (!_server.AddressSpace.TryGetNode(id, out var node))
            throw new UaException(UaStatusCodes.BadNodeIdUnknown, "The history node does not exist.");
        var status = _authorization?.Check(node!, permission) ?? UaStatusCodes.Good;
        if (status != UaStatusCodes.Good)
            throw new UaException(status, "The authenticated session cannot perform this history operation.");
        if (events)
        {
            var required = access == AccessLevelType.HistoryRead ? EventNotifierType.HistoryRead : EventNotifierType.HistoryWrite;
            if (node!.NodeClass is not (NodeClass.Object or NodeClass.View) || (node.EventNotifier & required) == 0)
                throw new UaException(UaStatusCodes.BadHistoryOperationUnsupported, "The node does not permit this event history operation.");
            return node;
        }
        if (node!.NodeClass != NodeClass.Variable)
            throw new UaException(UaStatusCodes.BadHistoryOperationUnsupported, "The node does not provide value history.");
        var allowed = node.Read(UaAttributeIds.UserAccessLevel).Value!.Value.GetByte();
        if ((allowed & (byte)access) == 0)
            throw new UaException(UaStatusCodes.BadUserAccessDenied, "The node does not permit this history operation.");
        return node;
    }

    /// <summary>
    /// 每次provider等待结束及分页交付前复查原节点、注释父节点与当前角色，失败由游标所有者统一释放。
    /// </summary>
    private void ValidateLease(UaHistoryContinuation lease)
    {
        var current = ValidateNode(lease.Node.NodeId, AccessLevelType.HistoryRead, lease.IsEvent);
        if (!ReferenceEquals(current, lease.Node))
            throw new UaException(UaStatusCodes.BadContinuationPointInvalid, "The history node instance has changed.");
        if (lease.SourceNode is { } source
            && !ReferenceEquals(ValidateNode(source.NodeId, AccessLevelType.HistoryRead), source))
            throw new UaException(UaStatusCodes.BadContinuationPointInvalid, "The annotation source instance has changed.");
    }

    /// <summary>
    /// 标准Annotations属性通过唯一反向HasProperty定位父变量，不依赖业务NodeId命名约定。
    /// </summary>
    private UaNode? AnnotationParent(UaNode node)
    {
        if (node.BrowseName.NamespaceIndex != 0 || node.BrowseName.Name != "Annotations") return null;
        var references = _server.AddressSpace.Browse(new BrowseDescription
        {
            NodeId = node.NodeId,
            BrowseDirection = BrowseDirection.Inverse,
            ReferenceTypeId = UaNodeIds.HasProperty,
            ResultMask = UaBrowseResultMasks.All
        });
        UaNode? parent = null;
        foreach (var reference in references)
        {
            if (reference.NodeId.ServerIndex != 0 || reference.NodeId.NamespaceUri != null
                || !_server.AddressSpace.TryGetNode(reference.NodeId.NodeId, out var candidate) || candidate!.NodeClass != NodeClass.Variable) continue;
            if (parent != null) throw new UaException(UaStatusCodes.BadHistoryOperationUnsupported, "The annotation property has more than one parent variable.");
            parent = candidate;
        }
        return parent ?? throw new UaException(UaStatusCodes.BadHistoryOperationUnsupported, "The annotation property has no parent variable.");
    }

    /// <summary>
    /// 固定已认证作者与服务器时间，历史修改按节点返回结果，未知副作用不自动重放。
    /// </summary>
    internal async ValueTask<HistoryUpdateResponse> UpdateAsync(HistoryUpdateRequest request, string? userName, CancellationToken cancellationToken)
    {
        var context = new UaHistoryUpdateContext(userName, _server.TimeProvider.GetUtcNow().UtcDateTime);
        var results = new HistoryUpdateResult[request.HistoryUpdateDetails!.Length];
        for (var index = 0; index < results.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
                if (_disposed) throw new UaException(UaStatusCodes.BadSessionClosed, "The history session has closed.");
            try
            {
                var details = UaMessageEncoding.DecodeExtension(request.HistoryUpdateDetails[index]) as HistoryUpdateDetails
                    ?? throw new UaException(UaStatusCodes.BadHistoryOperationInvalid, "HistoryUpdate details have an invalid encoding identity.");
                var id = details switch
                {
                    UpdateDataDetails value => value.NodeId,
                    DeleteAtTimeDetails value => value.NodeId,
                    UpdateStructureDataDetails value => value.NodeId,
                    UpdateEventDetails value => value.NodeId,
                    DeleteEventDetails value => value.NodeId,
                    DeleteRawModifiedDetails value => value.NodeId,
                    _ => throw new UaException(UaStatusCodes.BadHistoryOperationUnsupported,
                        "The requested history update is not supported.")
                };
                var permission = UpdatePermission(details);
                var node = ValidateNode(id, AccessLevelType.HistoryWrite, details is UpdateEventDetails or DeleteEventDetails, permission);
                var store = _server.HistoryStore ?? throw new UaException(UaStatusCodes.BadHistoryOperationUnsupported, "No history provider is configured.");
                if (details is UpdateEventDetails eventUpdate)
                {
                    results[index] = await (store as IUaEventHistoryStore
                        ?? throw new UaException(UaStatusCodes.BadHistoryOperationUnsupported, "The history provider does not support event updates."))
                        .UpdateEventsAsync(eventUpdate, context, _server.AddressSpace, cancellationToken).ConfigureAwait(false);
                    ValidateNode(id, AccessLevelType.HistoryWrite, true, permission);
                    continue;
                }
                if (details is UpdateStructureDataDetails annotationUpdate)
                {
                    var parent = AnnotationParent(node)
                        ?? throw new UaException(UaStatusCodes.BadHistoryOperationUnsupported, "Structured history requires a registered annotation property.");
                    ValidateNode(parent.NodeId, AccessLevelType.HistoryWrite, permission: permission);
                    results[index] = await _server.Subscriptions.UpdateAnnotationsAsync(new UpdateStructureDataDetails
                    {
                        NodeId = parent.NodeId,
                        PerformInsertReplace = annotationUpdate.PerformInsertReplace,
                        UpdateValues = annotationUpdate.UpdateValues
                    }, context, cancellationToken).ConfigureAwait(false);
                    ValidateNode(parent.NodeId, AccessLevelType.HistoryWrite, permission: permission);
                }
                else results[index] = details is UpdateDataDetails update
                    ? await UpdateValuesAsync(store, node, update, context, cancellationToken).ConfigureAwait(false)
                    : await store.UpdateAsync(details, context, cancellationToken).ConfigureAwait(false);
                ValidateNode(id, AccessLevelType.HistoryWrite, details is DeleteEventDetails, permission);
            }
            catch (UaException exception)
            {
                results[index] = new HistoryUpdateResult { StatusCode = exception.StatusCode };
            }
        }
        return new HistoryUpdateResponse { Results = results };
    }

    /// <summary>
    /// 插入、替换、插入或替换及删除使用各自标准权限位，未知操作不进入归档provider。
    /// </summary>
    private static PermissionType UpdatePermission(HistoryUpdateDetails details)
    {
        if (details is DeleteAtTimeDetails or DeleteEventDetails or DeleteRawModifiedDetails) return PermissionType.DeleteHistory;
        var operation = details switch
        {
            UpdateDataDetails data => data.PerformInsertReplace,
            UpdateStructureDataDetails structure => structure.PerformInsertReplace,
            UpdateEventDetails events => events.PerformInsertReplace,
            _ => throw new UaException(UaStatusCodes.BadHistoryOperationUnsupported, "The requested history update is not supported.")
        };
        return operation switch
        {
            PerformUpdateType.Insert => PermissionType.InsertHistory,
            PerformUpdateType.Replace => PermissionType.ModifyHistory,
            PerformUpdateType.Update => PermissionType.InsertHistory | PermissionType.ModifyHistory,
            PerformUpdateType.Remove => PermissionType.DeleteHistory,
            _ => throw new UaException(UaStatusCodes.BadHistoryOperationInvalid, "The history update operation is invalid.")
        };
    }

    /// <summary>
    /// 完整合法批次直接交给存储；含无效值时只压紧有效项，并按原始位置恢复逐值结果。
    /// </summary>
    private async ValueTask<HistoryUpdateResult> UpdateValuesAsync(IUaHistoryStore store, UaNode node, UpdateDataDetails update,
        UaHistoryUpdateContext context, CancellationToken cancellationToken)
    {
        var values = update.UpdateValues;
        if (values == null || values.Length == 0 || values.Length > 10000)
            return new HistoryUpdateResult { StatusCode = values == null || values.Length == 0 ? UaStatusCodes.BadNothingToDo : UaStatusCodes.BadTooManyOperations };
        uint[]? results = null;
        var acceptedCount = values.Length;
        for (var index = 0; index < values.Length; index++)
        {
            if (values[index].Value is { } value
                && !_server.AddressSpace.MatchesValue(value, node.DataType, node.ValueRank, node.DimensionLimits, 0))
            {
                (results ??= new uint[values.Length])[index] = UaStatusCodes.BadTypeMismatch;
                acceptedCount--;
            }
        }
        if (acceptedCount != 0)
        {
            var accepted = update;
            if (results != null)
            {
                var compacted = new UaDataValue[acceptedCount];
                var position = 0;
                for (var index = 0; index < values.Length; index++)
                    if (results[index] != UaStatusCodes.BadTypeMismatch) compacted[position++] = values[index];
                accepted = new UpdateDataDetails
                {
                    NodeId = node.NodeId,
                    PerformInsertReplace = update.PerformInsertReplace,
                    UpdateValues = compacted
                };
            }
            var response = await store.UpdateAsync(accepted, context, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode != UaStatusCodes.Good) return response;
            if (response.OperationResults?.Length != acceptedCount)
                throw new UaException(UaStatusCodes.BadUnexpectedError, "The history provider returned invalid update results.");
            if (results == null) return new HistoryUpdateResult { OperationResults = response.OperationResults };
            var acceptedIndex = 0;
            for (var index = 0; index < results.Length; index++)
                if (results[index] != UaStatusCodes.BadTypeMismatch) results[index] = response.OperationResults[acceptedIndex++];
        }
        return new HistoryUpdateResult { OperationResults = results };
    }

    /// <summary>
    /// 请求到达时按单调期限清理空闲 Token，无历史调用时不启动后台任务。
    /// </summary>
    private void Prune()
    {
        List<Guid>? expired = null;
        foreach (var entry in _tokens)
            if (_server.TimeProvider.GetElapsedTime(entry.Value.LastAccess).TotalSeconds >= _server.HistoryOptions.ContinuationLifetimeSeconds)
                (expired ??= new List<Guid>()).Add(entry.Key);
        if (expired == null) return;
        foreach (var token in expired)
        {
            var lease = _tokens[token];
            _tokens.Remove(token);
            Release(lease);
        }
    }

    /// <summary>
    /// 名额与正文预算只归还一次，游标只在其独占读取结束或空闲退出时释放。
    /// </summary>
    private void Release(UaHistoryContinuation lease)
    {
        if (!_leases.Remove(lease)) return;
        _retainedBytes -= lease.RetainedBytes;
        lease.Reader?.Dispose();
    }

    /// <summary>
    /// 同一用户重新绑定通道时仅迁移空闲游标及其准确预算；旧在途读取仍归旧代，完成后自行释放。
    /// </summary>
    internal UaHistorySession Resume(Func<UaDataValue, uint, UaQualifiedName, UaDataValue> encode, UaAuthorizationContext authorization)
    {
        var next = new UaHistorySession(_server, encode, authorization);
        lock (_gate)
        {
            if (_disposed) return next;
            foreach (var entry in _tokens)
            {
                var lease = entry.Value;
                next._tokens.Add(entry.Key, lease);
                next._leases.Add(lease);
                next._retainedBytes += lease.RetainedBytes;
                _leases.Remove(lease);
                _retainedBytes -= lease.RetainedBytes;
            }
            _tokens.Clear();
            _disposed = true;
        }
        return next;
    }

    /// <summary>
    /// 会话关闭立即退休全部空闲 Token，在途 provider 完成后由 finally 释放且不发布迟到页。
    /// </summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var lease in _tokens.Values) Release(lease);
            _tokens.Clear();
        }
    }
}
