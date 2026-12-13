using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace TOpcUa.TransportBenchmarks;

/// <summary>条件负载使用真实方法和发布服务，检查条件分支及刷新边界。</summary>
internal sealed partial class ReferenceClient
{
    /// <summary>实例及方法通过实际路径发现，不假定服务器生成的子节点身份。</summary>
    private NodeId _conditionSource, _conditionId, _conditionChange, _conditionAck, _conditionConfirm;
    /// <summary>搁置对象和方法分开绑定，避免把状态机方法错误地提交给条件根对象。</summary>
    private NodeId _conditionShelving, _conditionTimedShelve, _conditionUnshelve;

    /// <summary>准备独占条件来源和完整投影，监控项仍通过真实CreateMonitoredItems服务建立。</summary>
    private async ValueTask PrepareConditionAsync(ushort ns, CancellationToken cancellationToken)
    {
        _conditionSource = new NodeId(FanoutContract.OwnedName(ConditionContract.Source, _clientIndex), ns);
        _conditionId = new NodeId(FanoutContract.OwnedName(ConditionContract.Alarm, _clientIndex), ns);
        _conditionChange = new NodeId(FanoutContract.OwnedName(ConditionContract.Change, _clientIndex), ns);
        _conditionAck = await ConditionPathAsync("Acknowledge", cancellationToken);
        _conditionConfirm = await ConditionPathAsync("Confirm", cancellationToken);
        _conditionShelving = await ConditionPathAsync("ShelvingState", cancellationToken);
        _conditionTimedShelve = await ConditionPathAsync("ShelvingState/TimedShelve", cancellationToken);
        _conditionUnshelve = await ConditionPathAsync("ShelvingState/Unshelve", cancellationToken);
        _subscription = await CreateSubscriptionAsync(true, cancellationToken);
        var columns = new SimpleAttributeOperand[ConditionContract.Fields.Length];
        for (var index = 0; index < columns.Length; index++)
        {
            var path = ConditionContract.Fields[index];
            var names = new List<QualifiedName>();
            if (path.Length != 0)
                foreach (var name in path.Split('/')) names.Add(new QualifiedName(name));
            columns[index] = new SimpleAttributeOperand
            {
                TypeDefinitionId = index is 1 or 2 ? ObjectTypeIds.BaseEventType
                : index >= 5 ? ObjectTypeIds.OffNormalAlarmType : ObjectTypeIds.ConditionType,
                BrowsePath = names.ToArray(),
                AttributeId = path.Length == 0 ? Attributes.NodeId : Attributes.Value
            };
        }
        var response = (CreateMonitoredItemsResponse)await _discovery!.TransportChannel.SendRequestAsync(new CreateMonitoredItemsRequest
        {
            RequestHeader = Header(),
            SubscriptionId = _subscription,
            TimestampsToReturn = TimestampsToReturn.Neither,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest {
                ItemToMonitor = new ReadValueId { NodeId = _conditionSource, AttributeId = Attributes.EventNotifier },
                MonitoringMode = MonitoringMode.Reporting, RequestedParameters = new MonitoringParameters {
                    ClientHandle = 1, QueueSize = TransportContract.NotificationQueueCapacity, DiscardOldest = true,
                    Filter = new ExtensionObject(new EventFilter { SelectClauses = columns }) } } }
        }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        if (response.Results.Count != 1) throw new InvalidOperationException("The condition monitor result is incomplete.");
        Good(response.Results[0].StatusCode);
        if (response.Results[0].MonitoredItemId == 0)
            throw new InvalidOperationException("The condition monitor identity is invalid.");
    }

    /// <summary>完整路径走Translate服务，返回目标必须是单个、本地且无剩余路径的真实节点。</summary>
    private async ValueTask<NodeId> ConditionPathAsync(string path, CancellationToken cancellationToken)
    {
        var elements = new List<RelativePathElement>();
        foreach (var name in path.Split('/'))
            elements.Add(new RelativePathElement
            {
                ReferenceTypeId = ReferenceTypeIds.HierarchicalReferences,
                IncludeSubtypes = true,
                TargetName = new QualifiedName(name)
            });
        var response = (TranslateBrowsePathsToNodeIdsResponse)await _discovery!.TransportChannel.SendRequestAsync(new TranslateBrowsePathsToNodeIdsRequest
        {
            RequestHeader = Header(),
            BrowsePaths = new[] { new BrowsePath {
            StartingNode = _conditionId, RelativePath = new RelativePath { Elements = elements.ToArray() } } }
        }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        if (response.Results.Count != 1) throw new InvalidOperationException("The condition path response is incomplete.");
        var result = response.Results[0]; Good(result.StatusCode);
        if (result.Targets.Count != 1 || result.Targets[0].RemainingPathIndex != uint.MaxValue)
            throw new InvalidOperationException("The condition path is missing or ambiguous.");
        return ExpandedNodeId.ToNodeId(result.Targets[0].TargetId, _discovery!.TransportChannel.MessageContext.NamespaceUris);
    }

    /// <summary>每轮真实激活、刷新、搁置、确认及恢复；分支场景额外处理旧代次而不丢弃其EventId。</summary>
    private async ValueTask ConditionLifecycleAsync(CancellationToken cancellationToken)
    {
        await ConditionCallAsync(_conditionSource, _conditionChange, cancellationToken, Variant.From(true));
        var active = await WaitConditionAsync(false, true, false, false, true, cancellationToken);
        await InjectFaultAsync(cancellationToken);
        if (_workload == "ConditionBranches")
        {
            await ConditionCallAsync(_conditionSource, _conditionChange, cancellationToken, Variant.From(false));
            await WaitConditionAsync(false, false, false, false, true, cancellationToken);
            await ConditionCallAsync(_conditionSource, _conditionChange, cancellationToken, Variant.From(true));
            var snapshot = await RefreshConditionsAsync(cancellationToken);
            ConditionNotice? branch = null;
            foreach (var value in snapshot)
                if (value.Branch && value.Retain && !value.Active && !value.Acked) branch = value;
                else if (!value.Branch && value.Active && !value.Acked) active = value;
            if (branch == null) throw new InvalidOperationException("Condition refresh omitted the retained prior occurrence.");
            await CompleteConditionAsync(branch, cancellationToken);
            snapshot = await RefreshConditionsAsync(cancellationToken);
            active = snapshot.Find(static value => !value.Branch && value.Active && value.Retain && !value.Acked)
                ?? throw new InvalidOperationException("Condition refresh omitted the current occurrence after branch completion.");
        }
        else if (_workload == "ConditionRecovery")
        {
            await RecoverDisconnectedSessionAsync(cancellationToken);
            var enabled = (SetPublishingModeResponse)await _discovery!.TransportChannel.SendRequestAsync(new SetPublishingModeRequest { RequestHeader = Header(), SubscriptionIds = new[] { _subscription }, PublishingEnabled = true }, cancellationToken);
            Good(enabled.ResponseHeader.ServiceResult); RequireStatuses(enabled.Results, 1);
            var snapshot = await RefreshConditionsAsync(cancellationToken);
            var found = false;
            foreach (var value in snapshot)
                if (!value.Branch && value.Active && value.Retain && !value.Acked) { active = value; found = true; }
            if (!found) throw new InvalidOperationException("Recovery lost the retained condition occurrence.");
        }
        else
        {
            await ConditionCallAsync(_conditionShelving, _conditionTimedShelve, cancellationToken, Variant.From(5000d));
            await ConditionCallAsync(_conditionShelving, _conditionUnshelve, cancellationToken);
            var snapshot = await RefreshConditionsAsync(cancellationToken);
            var found = false;
            foreach (var value in snapshot)
                if (!value.Branch && value.Active && value.Retain && !value.Acked) { active = value; found = true; }
            if (!found) throw new InvalidOperationException("Condition refresh did not return the active retained occurrence.");
        }
        await CompleteConditionAsync(active, cancellationToken);
        await ConditionCallAsync(_conditionSource, _conditionChange, cancellationToken, Variant.From(false));
        await WaitConditionAsync(false, false, true, true, false, cancellationToken);
    }

    /// <summary>确认和二次确认分别使用最新真实EventId，分支退场必须观察到Retain清除。</summary>
    private async ValueTask CompleteConditionAsync(ConditionNotice value, CancellationToken cancellationToken)
    {
        await ConditionCallAsync(_conditionId, _conditionAck, cancellationToken, Variant.From(ByteString.From(value.EventId)), Variant.From(new LocalizedText("Acknowledged")));
        var acknowledged = await WaitConditionAsync(value.Branch, value.Active, true, false, true, cancellationToken);
        await ConditionCallAsync(_conditionId, _conditionConfirm, cancellationToken, Variant.From(ByteString.From(acknowledged.EventId)), Variant.From(new LocalizedText("Confirmed")));
        await WaitConditionAsync(value.Branch, value.Active, true, true, value.Active, cancellationToken);
    }

    /// <summary>标准Refresh必须产生完整开始和结束标记，标记外的排队事件不作为快照。</summary>
    private async ValueTask<List<ConditionNotice>> RefreshConditionsAsync(CancellationToken cancellationToken)
    {
        await ConditionCallAsync(ObjectTypeIds.ConditionType, MethodIds.ConditionType_ConditionRefresh, cancellationToken, Variant.From(_subscription));
        var result = new List<ConditionNotice>();
        var started = false;
        for (var attempt = 0; attempt < TransportContract.MaximumPublishResponses; attempt++)
            foreach (var value in await ReadConditionEventsAsync(cancellationToken))
            {
                if (value.Marker == 1) { if (started) throw new InvalidOperationException("Condition refresh started twice."); started = true; }
                else if (value.Marker == 2) { if (!started) throw new InvalidOperationException("Condition refresh ended without a start."); return result; }
                else if (started) result.Add(value);
            }
        throw new InvalidOperationException("Condition refresh did not complete.");
    }

    /// <summary>消费真实发布直到目标状态出现，有限响应预算防止丢失事件变成无限等待。</summary>
    private async ValueTask<ConditionNotice> WaitConditionAsync(bool branch, bool active, bool acked, bool confirmed, bool retain, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < TransportContract.MaximumPublishResponses; attempt++)
            foreach (var value in await ReadConditionEventsAsync(cancellationToken))
                if (value.Marker == 0 && value.Branch == branch && value.Active == active && value.Acked == acked
                    && value.Confirmed == confirmed && value.Retain == retain) return value;
        throw new InvalidOperationException("The condition transition was not published.");
    }

    /// <summary>每个控制方法都检查服务、方法、参数及空输出合同。</summary>
    private async ValueTask ConditionCallAsync(NodeId target, NodeId method, CancellationToken cancellationToken, params Variant[] arguments)
    {
        var response = (CallResponse)await _discovery!.TransportChannel.SendRequestAsync(new CallRequest { RequestHeader = Header(), MethodsToCall = new[] { new CallMethodRequest { ObjectId = target, MethodId = method, InputArguments = arguments } } }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        if (response.Results.Count != 1) throw new InvalidOperationException("The condition method result is incomplete.");
        var result = response.Results[0]; Good(result.StatusCode);
        foreach (var status in result.InputArgumentResults) Good(status);
        if (result.OutputArguments.Count != 0)
            throw new InvalidOperationException("The condition method returned unexpected outputs.");
    }

    /// <summary>投影逐列验证并重传完整通知；下一次Publish才确认，保留真实重传队列成本。</summary>
    private async ValueTask<List<ConditionNotice>> ReadConditionEventsAsync(CancellationToken cancellationToken)
    {
        var response = (PublishResponse)await _discovery!.TransportChannel.SendRequestAsync(new PublishRequest
        {
            RequestHeader = Header(),
            SubscriptionAcknowledgements = _sequence == 0 ? ArrayOf<SubscriptionAcknowledgement>.Empty : new[] {
            new SubscriptionAcknowledgement { SubscriptionId = _subscription, SequenceNumber = _sequence } }
        }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult); RequireStatuses(response.Results, _sequence == 0 ? 0 : 1);
        var result = new List<ConditionNotice>();
        var message = response.NotificationMessage;
        if (response.SubscriptionId != _subscription || message.SequenceNumber == 0)
            throw new InvalidOperationException("Condition publish returned an invalid identity.");
        _sequence = 0;
        if (message.NotificationData.Count == 0) return result;
        var replay = (RepublishResponse)await _discovery!.TransportChannel.SendRequestAsync(new RepublishRequest { RequestHeader = Header(), SubscriptionId = _subscription, RetransmitSequenceNumber = message.SequenceNumber }, cancellationToken);
        Good(replay.ResponseHeader.ServiceResult);
        if (!message.IsEqual(replay.NotificationMessage))
            throw new InvalidOperationException("Condition republish changed the notification.");
        _sequence = message.SequenceNumber;
        foreach (var extension in message.NotificationData)
        {
            if (!extension.TryGetValue(out EventNotificationList? events))
                throw new InvalidOperationException("Condition publish returned a non-event notification.");
            foreach (var notification in events.Events)
            {
                var fields = notification.EventFields.Memory.ToArray();
                if (notification.ClientHandle != 1 || fields.Length != ConditionContract.Fields.Length)
                    throw new InvalidOperationException("The condition event projection is incomplete.");
                var type = fields[2].GetNodeId();
                if (type == ObjectTypeIds.RefreshStartEventType) { result.Add(new ConditionNotice(Array.Empty<byte>(), false, false, false, false, false, 1)); continue; }
                if (type == ObjectTypeIds.RefreshEndEventType) { result.Add(new ConditionNotice(Array.Empty<byte>(), false, false, false, false, false, 2)); continue; }
                if (fields[0].GetNodeId() != _conditionId) throw new InvalidOperationException("The event belongs to another condition.");
                var eventId = fields[1].GetByteString().Memory.ToArray();
                if (eventId.Length == 0) throw new InvalidOperationException("The condition EventId is empty.");
                result.Add(new ConditionNotice(eventId, !fields[3].GetNodeId().IsNull, fields[4].GetBoolean(),
                    fields[5].GetBoolean(), fields[6].GetBoolean(), fields[7].GetBoolean(), 0));
            }
        }
        return result;
    }
}

