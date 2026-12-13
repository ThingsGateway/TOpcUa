using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.TransportBenchmarks;

/// <summary>使用新驱动公开会话和服务，计量包含请求构造以及完整响应消费。</summary>
internal sealed partial class CandidateClient : ITransportBenchmarkClient
{
    /// <summary>一个宿主独占一条连接及一个匿名会话，退出时释放全部在途请求。</summary>
    private UaClient _client;

    /// <summary>安全负载拥有证书来源，其生命周期覆盖整个产品连接。</summary>
    private readonly CandidateSecurity? _security;

    /// <summary>发现和新会话必须继续匹配当前通道的策略及模式。</summary>
    private readonly TransportSecurity _settings;

    /// <summary>端点扫描直接比较协议枚举，计量内不反复格式化安全模式名称。</summary>
    private readonly MessageSecurityMode _mode;

    /// <summary>负载身份在启动时固定，采样中不改变语义。</summary>
    private readonly string _workload;

    /// <summary>批量只影响一次服务的节点数量，服务端图始终保持完整规模。</summary>
    private readonly int _batchSize;

    /// <summary>客户端身份隔离事件源和动态节点，变量批次位于同一完整模型的独占区间。</summary>
    private readonly int _clientIndex, _nodeOffset;

    /// <summary>协议节点身份在命名空间发现后建立，热路径不重复解析文本身份。</summary>
    private UaNodeId[] _nodes = Array.Empty<UaNodeId>();

    /// <summary>混合错误负载预先固定缺失节点身份，计量内仍构造和提交完整请求。</summary>
    private UaNodeId[] _missingNodes = Array.Empty<UaNodeId>();

    /// <summary>期望名称作为业务输入预先保存，双方校验不引入不同的格式化负载。</summary>
    private string[] _names = Array.Empty<string>();

    /// <summary>浏览对象使用服务器实际分配的命名空间。</summary>
    private UaNodeId _values;

    /// <summary>求和对象在连接后绑定实际命名空间。</summary>
    private UaNodeId _calculator;

    /// <summary>方法身份与所属对象分别校验和提交。</summary>
    private UaNodeId _add;

    /// <summary>监控配置和发布负载的订阅由当前真实会话拥有，关闭会话时统一回收。</summary>
    private uint _subscription;

    /// <summary>前一条通知在后继 Publish 时确认，保留真实重传队列成本。</summary>
    private uint _sequence;

    /// <summary>独立写入会话在原物理连接断开期间继续产生真实通知，随宿主统一退场。</summary>
    private CandidateClient? _recoveryWriter;

    /// <summary>保留最后一个尚未确认的完整通知，恢复后核对原序号及正文。</summary>
    private NotificationMessage? _recoveryMessage;

    /// <summary>动态节点身份在计量外固定，每轮删除后可复用；创建和删除成本仍保留在操作内。</summary>
    private UaNodeId[] _managedNodes = Array.Empty<UaNodeId>();

    /// <summary>历史节点和输入种类在连接后固定，原始数据与聚合数据使用独立归档。</summary>
    private UaNodeId _historyNode;

    /// <summary>聚合预期来自源生成目录，普通历史读取不分配聚合状态。</summary>
    private AggregateInput? _aggregate;

    /// <summary>修改档案的合法提交时间窗由真实更新请求前后确定，读取时逐条核验。</summary>
    private DateTime _historyChangedFrom, _historyChangedTo;

    /// <summary>事件身份与消息作为固定业务预期，计量内只构造协议请求并消费真实返回值。</summary>
    private byte[][] _eventIds = Array.Empty<byte[]>();

    /// <summary>预期消息在准备阶段按事件位置保存，完整字段校验不逐条重新格式化。</summary>
    private string[] _eventMessages = Array.Empty<string>();

    /// <summary>实时事件的来源和触发方法使用发现后的真实命名空间。</summary>
    private UaNodeId _eventSource, _raiseEvents;

    /// <summary>固定业务负载，连接与预热由共享计量器在测量外安排。</summary>
    internal CandidateClient(string workload, int batchSize, TransportSecurity? security = null, int clientIndex = 0)
    {
        _workload = workload;
        _batchSize = batchSize;
        _clientIndex = clientIndex;
        _nodeOffset = FanoutContract.NodeOffset(workload, clientIndex, batchSize);
        _settings = security ?? TransportSecurity.None;
        _mode = _settings.Mode == "Sign" ? MessageSecurityMode.Sign
            : _settings.Mode == "SignAndEncrypt" ? MessageSecurityMode.SignAndEncrypt : MessageSecurityMode.None;
        _security = _settings.IsProtected ? new CandidateSecurity(_settings, false) : null;
        try { _client = _security?.CreateClient() ?? new UaClient { ApplicationUri = TransportContract.ClientUri, RequestedSessionTimeout = TransportContract.SessionTimeout, OperationTimeout = TransportContract.OperationTimeout }; }
        catch { _security?.Dispose(); throw; }
    }

    /// <summary>写入与结果核验使用同一个全局节点下标，保持多客户端分区的确定性初值。</summary>
    private double VariableValue(int iteration, int index) => TransportContract.Value(iteration, _nodeOffset + index);

    /// <summary>通过真实NamespaceArray定位模型，拒绝缺失、重复URI及错误类型。</summary>
    public async ValueTask ConnectAsync(string endpoint, CancellationToken cancellationToken)
    {
        await OpenBenchmarkChannelAsync(_client, endpoint, cancellationToken);
        await _client.OpenSessionAsync(cancellationToken);
        var response = await _client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { new ReadValueId { NodeId = UaNodeIds.NamespaceArray, AttributeId = UaAttributeIds.Value },
                new ReadValueId { NodeId = UaNodeIds.ServerDiagnosticsEnabledFlag, AttributeId = UaAttributeIds.Value } }
        }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        if (response.Results is not { Length: 2 } || response.Results[0].Value is not { Type: UaBuiltInType.String, IsArray: true, Value: string[] uris })
            throw new InvalidOperationException("The namespace response is incomplete.");
        Good(response.Results[0].StatusCode);
        Good(response.Results[1].StatusCode);
        if (response.Results[1].Value is not { Type: UaBuiltInType.Boolean, IsArray: false } diagnostics
            || diagnostics.GetBoolean() != TransportContract.DiagnosticsEnabled)
            throw new InvalidOperationException("The server diagnostics setting does not match the benchmark contract.");
        var index = Array.IndexOf(uris, TransportContract.ModelUri);
        if (index <= 0 || index > ushort.MaxValue || Array.LastIndexOf(uris, TransportContract.ModelUri) != index)
            throw new InvalidOperationException("The model namespace is missing or ambiguous.");
        var ns = checked((ushort)index);
        if (FanoutContract.ModelNodeCount > TransportContract.VariableCount)
        {
            var last = FanoutContract.ModelNodeCount - 1;
            var extent = await _client.ReadAsync(new ReadRequest
            {
                TimestampsToReturn = TimestampsToReturn.Neither,
                NodesToRead = new[] { new ReadValueId { NodeId = new UaNodeId(TransportContract.VariableName(last), ns),
                    AttributeId = UaAttributeIds.Value } }
            }, cancellationToken);
            Good(extent.ResponseHeader.ServiceResult);
            if (extent.Results is not { Length: 1 } || extent.Results[0].StatusCode != UaStatusCodes.Good
                || extent.Results[0].Value is not { Type: UaBuiltInType.Double, IsArray: false } actual
                || actual.GetDouble() != TransportContract.Value(0, last))
                throw new InvalidOperationException("The server did not install the complete fanout model.");
        }
        _nodes = new UaNodeId[TransportContract.VariableCount];
        _names = new string[_nodes.Length];
        for (var position = 0; position < _nodes.Length; position++)
        {
            _names[position] = TransportContract.VariableName(_nodeOffset + position);
            _nodes[position] = new UaNodeId(_names[position], ns);
        }
        _values = new UaNodeId(TransportContract.ValuesName, ns);
        if (_workload is "ReadMixed" or "WriteMixed")
        {
            _missingNodes = new UaNodeId[_batchSize];
            for (var position = 0; position < _missingNodes.Length; position++)
                _missingNodes[position] = new UaNodeId(TransportContract.MissingVariableName(position), ns);
        }
        _calculator = new UaNodeId(TransportContract.CalculatorName, ns);
        _add = new UaNodeId(TransportContract.AddName, ns);
        if (TransportContract.IsEventWorkload(_workload))
        {
            _eventSource = new UaNodeId(FanoutContract.OwnedName(TransportContract.EventSourceName, _clientIndex), ns);
            _raiseEvents = new UaNodeId(FanoutContract.OwnedName(TransportContract.RaiseEventsName, _clientIndex), ns);
            _eventMessages = new string[_workload == "EventsFiltered" ? _batchSize * 2 : _batchSize];
            for (var position = 0; position < _eventMessages.Length; position++)
                _eventMessages[position] = TransportContract.EventMessage(position, _workload);
            _subscription = await CreateSubscriptionAsync(true, cancellationToken);
            await CreateEventMonitorAsync(cancellationToken);
        }
        if (HistoryContract.IsWorkload(_workload)) await PrepareHistoryAsync(ns, cancellationToken);
        if (FileSystemContract.RequiresMount(_workload)) await PrepareFileSystemAsync(cancellationToken);
        if (ConditionContract.IsWorkload(_workload)) await PrepareConditionAsync(ns, cancellationToken);
        if (ModelContract.IsWorkload(_workload)) await PrepareModelsAsync(uris, cancellationToken);
        if (_workload == "NodeLifecycle")
        {
            _managedNodes = new UaNodeId[_batchSize];
            for (var position = 0; position < _managedNodes.Length; position++)
                _managedNodes[position] = new UaNodeId(FanoutContract.OwnedName(_names[position] + ".Dynamic", _clientIndex), ns);
        }
        if (_workload is "MonitoredItemLifecycle" or "DataChange" or "DataChangeRepublish" or "RecoveryNotifications" or "TransferRetainedOwnership" or "SessionRecovery")
            _subscription = await CreateSubscriptionAsync(_workload is "DataChange" or "DataChangeRepublish" or "RecoveryNotifications", cancellationToken);
        if (_workload is "DataChange" or "DataChangeRepublish" or "RecoveryNotifications")
        {
            await CreateMonitoredItemsAsync(MonitoringMode.Reporting, cancellationToken);
            await ConsumeChangesAsync(0, cancellationToken);
        }
        if (_workload == "RecoveryNotifications")
        {
            _recoveryWriter = new CandidateClient("Read", _batchSize, _settings, _clientIndex);
            await _recoveryWriter.ConnectAsync(endpoint, cancellationToken);
        }
    }

    /// <summary>通过当前会话读取命名空间切片、带错位编码的属性或诊断开关，核对完整值、错误码和时标。</summary>
    private async ValueTask ReadStandardNodeAsync(CancellationToken cancellationToken)
    {
        var item = _workload switch
        {
            "ReadNamespaceSlice" => new ReadValueId { NodeId = UaNodeIds.NamespaceArray, AttributeId = UaAttributeIds.Value, IndexRange = "0" },
            "ReadAttributeEncoding" => new ReadValueId
            {
                NodeId = UaNodeIds.NamespaceArray,
                AttributeId = UaAttributeIds.BrowseName,
                DataEncoding = new UaQualifiedName(0, UaXmlNames.DefaultBinary)
            },
            _ => new ReadValueId { NodeId = UaNodeIds.ServerDiagnosticsEnabledFlag, AttributeId = UaAttributeIds.Value }
        };
        var response = await _client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { item }
        }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        if (response.Results is not { Length: 1 } results)
            throw new InvalidOperationException("Read returned an incomplete standard node result.");
        var result = results[0];
        var valid = _workload switch
        {
            "ReadNamespaceSlice" => result.StatusCode == UaStatusCodes.Good && result.Value is { Type: UaBuiltInType.String, IsArray: true, Value: string[] { Length: 1 } uris }
                && uris[0] == UaBinarySchema.UaNamespaceUri,
            "ReadAttributeEncoding" => result.StatusCode == UaStatusCodes.BadDataEncodingInvalid
                && result.Value is null or { Type: UaBuiltInType.Null },
            _ => result.StatusCode == UaStatusCodes.Good && result.Value is { Type: UaBuiltInType.Boolean, IsArray: false } flag
                && flag.GetBoolean() == TransportContract.DiagnosticsEnabled
        };
        if (!valid || result.SourceTimestamp != null || result.ServerTimestamp != null)
            throw new InvalidOperationException("Read did not preserve the standard node value, status and timestamps.");
    }

    /// <summary>同一请求消费标准服务器身份、命名空间、诊断开关及对象属性，逐项校验线类型与结果所有权。</summary>
    private async ValueTask ReadStandardObjectsAsync(CancellationToken cancellationToken)
    {
        var response = await _client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[]
        {
            new ReadValueId { NodeId = UaNodeIds.ServerArray, AttributeId = UaAttributeIds.Value },
            new ReadValueId { NodeId = UaNodeIds.NamespaceArray, AttributeId = UaAttributeIds.Value },
            new ReadValueId { NodeId = UaNodeIds.ServerDiagnosticsEnabledFlag, AttributeId = UaAttributeIds.Value },
            new ReadValueId { NodeId = UaNodeIds.Server, AttributeId = UaAttributeIds.NodeClass },
            new ReadValueId { NodeId = UaNodeIds.Server, AttributeId = UaAttributeIds.BrowseName }
        }
        }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        if (response.Results is not { Length: 5 } values)
            throw new InvalidOperationException("The standard object response is incomplete.");
        foreach (var value in values)
        {
            Good(value.StatusCode);
            if (value.SourceTimestamp != null || value.ServerTimestamp != null)
                throw new InvalidOperationException("The standard object response contains unrequested timestamps.");
        }
        if (values[0].Value is not { Type: UaBuiltInType.String, IsArray: true, Value: string[] servers }
            || servers.Length == 0 || servers[0] != TransportContract.ServerUri
            || values[1].Value is not { Type: UaBuiltInType.String, IsArray: true, Value: string[] namespaces }
            || namespaces.Length < 2 || namespaces[0] != UaBinarySchema.UaNamespaceUri
            || Array.IndexOf(namespaces, TransportContract.ModelUri) <= 0
            || values[2].Value is not { Type: UaBuiltInType.Boolean, IsArray: false } flag
            || flag.GetBoolean() != TransportContract.DiagnosticsEnabled
            || values[3].Value is not { Type: UaBuiltInType.Int32, IsArray: false } nodeClass || nodeClass.GetInt32() != (int)NodeClass.Object
            || values[4].Value is not { Type: UaBuiltInType.QualifiedName, IsArray: false, Value: UaQualifiedName name }
            || name != new UaQualifiedName(0, "Server"))
            throw new InvalidOperationException("The standard object response changed its identity, type or value.");
    }

    /// <summary>执行完整业务样本；多服务生命周期及并发分支均完成全部响应校验后返回。</summary>
    public async ValueTask InvokeAsync(int iteration, CancellationToken cancellationToken)
    {
        _faultPending = FaultContract.Enabled || _workload == "HostingRecovery";
        if (_faultPending) await PrepareFaultControlAsync(cancellationToken);
        if (_workload is not ("SubscriptionLifecycle" or "MonitoredItemLifecycle" or "SessionLifecycle" or "SessionReactivation"
                or "SessionExpiration" or "AuthenticationGeneration" or "SessionShared4" or "SessionShared16" or "HostingLifecycle")
            && !HistoryContract.IsWorkload(_workload) && !MonitorContract.IsWorkload(_workload)
            && !ModelContract.IsWorkload(_workload) && !ConditionContract.IsWorkload(_workload) && !FileSystemContract.IsWorkload(_workload))
            await InjectFaultAsync(cancellationToken);
        if (PersistenceContract.IsWorkload(_workload))
            await PersistenceRestartAsync(iteration, cancellationToken);
        else if (MonitorContract.IsWorkload(_workload))
            await MonitorWorkloadAsync(iteration, cancellationToken);
        else if (SecurityContract.IsWorkload(_workload))
            await SecurityWorkloadAsync(iteration, cancellationToken);
        else if (ModelContract.IsWorkload(_workload))
            await ModelWorkloadAsync(iteration, cancellationToken);
        else if (ChannelContract.IsWorkload(_workload))
            await ChannelWorkloadAsync(iteration, cancellationToken);
        else if (ConditionContract.IsWorkload(_workload))
            await ConditionLifecycleAsync(cancellationToken);
        else if (_workload == "FileDirectoryLifecycle")
            await FileDirectoryAsync(iteration, cancellationToken);
        else if (FileSystemContract.IsWorkload(_workload))
            await FileStreamAsync(iteration, cancellationToken);
        else if (LiveAggregateContract.IsWorkload(_workload))
            await LiveAggregateAsync(cancellationToken);
        else if (TransportContract.IsEventWorkload(_workload))
        {
            await ReportEventsAsync(iteration, cancellationToken);
            await ConsumeEventsAsync(iteration, cancellationToken);
        }
        else if (HistoryContract.IsMutation(_workload))
            await HistoryMutationAsync(iteration, cancellationToken);
        else if (HistoryContract.IsWorkload(_workload))
            await ReadHistoryAsync(cancellationToken);
        else if (_workload is "Browse" or "BrowsePaged")
            await BrowseAsync(cancellationToken);
        else if (_workload == "Translate")
            await TranslateAsync(cancellationToken);
        else if (_workload == "RegisterRead")
            await RegisterReadAsync(cancellationToken);
        else if (TransportContract.IsQueryWorkload(_workload) || TransportContract.IsDiscoveryRefusal(_workload))
            await VerifyServiceRefusalAsync(cancellationToken);
        else if (_workload == "Call")
            await CallAsync(iteration, cancellationToken);
        else if (_workload is "FindServers" or "GetEndpoints")
            await DiscoverAsync(cancellationToken);
        else if (_workload is "SessionLifecycle" or "SessionReactivation" or "SessionExpiration" or "AuthenticationGeneration")
            await SessionLifecycleAsync(cancellationToken);
        else if (_workload is "SessionShared4" or "SessionShared16" or "HostingLifecycle")
        {
            var operations = new Task[_workload == "SessionShared16" ? 16 : 4];
            var start = 0;
            if (_faultPending)
            {
                var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                operations[0] = SessionLifecycleAsync(cancellationToken, ready).AsTask();
                await Task.WhenAny(ready.Task, operations[0]);
                if (!ready.Task.IsCompletedSuccessfully) await operations[0];
                start = 1;
            }
            for (var index = start; index < operations.Length; index++)
                operations[index] = SessionLifecycleAsync(cancellationToken).AsTask();
            await Task.WhenAll(operations);
        }
        else if (_workload == "SessionRecovery")
            await RecoverDisconnectedSessionAsync(cancellationToken);
        else if (_workload == "RecoveryNotifications")
            await RecoverNotificationsAsync(iteration, cancellationToken);
        else if (_workload == "ChannelLifecycle")
            await ChannelLifecycleAsync(cancellationToken);
        else if (_workload == "CancelUnmatched")
        {
            var response = await _client.CancelAsync(new CancelRequest { RequestHandle = uint.MaxValue }, cancellationToken);
            Good(response.ResponseHeader.ServiceResult);
            if (response.CancelCount != 0) throw new InvalidOperationException("Cancel matched an unexpected request.");
            await ReadValuesAsync(0, 0, cancellationToken);
        }
        else if (_workload == "TransferRetainedOwnership")
            await VerifyTransferOwnershipAsync(iteration, cancellationToken);
        else if (_workload == "ReadMixed")
            await ReadMixedAsync(cancellationToken);
        else if (_workload is "ReadNamespaceSlice" or "ReadAttributeEncoding" or "ReadDiagnosticsFlag")
            await ReadStandardNodeAsync(cancellationToken);
        else if (_workload == "StandardObjects")
            await ReadStandardObjectsAsync(cancellationToken);
        else if (_workload == "WriteMixed")
            await WriteMixedAsync(iteration, cancellationToken);
        else if (_workload is "ReadConcurrent4" or "ReadConcurrent16")
            await ReadConcurrentAsync(cancellationToken);
        else if (_workload == "SubscriptionLifecycle")
            await SubscriptionLifecycleAsync(cancellationToken);
        else if (_workload == "MonitoredItemLifecycle")
            await MonitoredItemLifecycleAsync(cancellationToken);
        else if (_workload == "NodeLifecycle")
            await NodeLifecycleAsync(iteration, cancellationToken);
        else if (_workload is "DataChange" or "DataChangeRepublish")
        {
            var writes = new WriteValue[_batchSize];
            for (var index = 0; index < writes.Length; index++)
                writes[index] = new WriteValue
                {
                    NodeId = _nodes[index],
                    AttributeId = UaAttributeIds.Value,
                    Value = new UaDataValue(UaVariant.FromDouble(VariableValue(iteration + 1, index)))
                };
            var response = await _client.WriteAsync(new WriteRequest { NodesToWrite = writes }, cancellationToken);
            Good(response.ResponseHeader.ServiceResult);
            RequireStatuses(response.Results, _batchSize);
            await ConsumeChangesAsync(iteration + 1, cancellationToken);
        }
        else
        {
            if (_workload is "WriteRead" or "HostingMixed" or "HostingRecovery")
            {
                var writes = new WriteValue[_batchSize];
                for (var index = 0; index < writes.Length; index++)
                    writes[index] = new WriteValue
                    {
                        NodeId = _nodes[index],
                        AttributeId = UaAttributeIds.Value,
                        Value = new UaDataValue(UaVariant.FromDouble(VariableValue(iteration, index)))
                    };
                var response = await _client.WriteAsync(new WriteRequest { NodesToWrite = writes }, cancellationToken);
                Good(response.ResponseHeader.ServiceResult);
                if (response.Results?.Length != _batchSize) throw new InvalidOperationException("Write returned an incomplete batch.");
                foreach (var status in response.Results) Good(status);
            }
            await ReadValuesAsync(_workload is "WriteRead" or "HostingMixed" or "HostingRecovery" ? iteration : 0, 0, cancellationToken);
            if (_workload is "HostingMixed" or "HostingRecovery")
            {
                await CallAsync(iteration, cancellationToken);
                var reads = new Task[4];
                for (var index = 0; index < reads.Length; index++) reads[index] = ReadValuesAsync(iteration, 0, cancellationToken).AsTask();
                await Task.WhenAll(reads);
            }
        }
    }

    /// <summary>同批保留正常值、缺失节点和不适用属性的准确顺序，拒绝之后再读取完整正常批次。</summary>
    private async ValueTask ReadMixedAsync(CancellationToken cancellationToken)
    {
        var reads = new ReadValueId[_batchSize * TransportContract.MixedResultWidth];
        for (var index = 0; index < _batchSize; index++)
        {
            var start = index * TransportContract.MixedResultWidth;
            reads[start + TransportContract.MixedValueOffset] = new ReadValueId { NodeId = _nodes[index], AttributeId = UaAttributeIds.Value };
            reads[start + TransportContract.MixedMissingOffset] = new ReadValueId { NodeId = _missingNodes[index], AttributeId = UaAttributeIds.Value };
            reads[start + TransportContract.MixedInvalidOffset] = new ReadValueId { NodeId = _nodes[index], AttributeId = UaAttributeIds.Executable };
        }
        var response = await _client.ReadAsync(new ReadRequest { TimestampsToReturn = TimestampsToReturn.Neither, NodesToRead = reads }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        if (response.Results?.Length != reads.Length) throw new InvalidOperationException("Mixed Read returned an incomplete batch.");
        for (var index = 0; index < _batchSize; index++)
        {
            var start = index * TransportContract.MixedResultWidth;
            var value = response.Results[start + TransportContract.MixedValueOffset];
            Good(value.StatusCode);
            if (value.Value is not { Type: UaBuiltInType.Double, IsArray: false } variant
                || variant.GetDouble() != VariableValue(0, index) || value.SourceTimestamp != null || value.ServerTimestamp != null)
                throw new InvalidOperationException("Mixed Read did not preserve its successful value.");
            RequireReadError(response.Results[start + TransportContract.MixedMissingOffset], UaStatusCodes.BadNodeIdUnknown);
            RequireReadError(response.Results[start + TransportContract.MixedInvalidOffset], UaStatusCodes.BadAttributeIdInvalid);
        }
        await ReadValuesAsync(0, 0, cancellationToken);
    }

    /// <summary>成功写入后紧跟缺失节点和错误类型，读回必须保留成功值且继续使用原会话。</summary>
    private async ValueTask WriteMixedAsync(int iteration, CancellationToken cancellationToken)
    {
        var writes = new WriteValue[_batchSize * TransportContract.MixedResultWidth];
        for (var index = 0; index < _batchSize; index++)
        {
            var start = index * TransportContract.MixedResultWidth;
            var value = new UaDataValue(UaVariant.FromDouble(VariableValue(iteration + 1, index)));
            writes[start + TransportContract.MixedValueOffset] = new WriteValue { NodeId = _nodes[index], AttributeId = UaAttributeIds.Value, Value = value };
            writes[start + TransportContract.MixedMissingOffset] = new WriteValue { NodeId = _missingNodes[index], AttributeId = UaAttributeIds.Value, Value = value };
            writes[start + TransportContract.MixedInvalidOffset] = new WriteValue
            {
                NodeId = _nodes[index],
                AttributeId = UaAttributeIds.Value,
                Value = new UaDataValue(new UaVariant(UaBuiltInType.String, _names[index]))
            };
        }
        var response = await _client.WriteAsync(new WriteRequest { NodesToWrite = writes }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        if (response.Results?.Length != writes.Length) throw new InvalidOperationException("Mixed Write returned an incomplete batch.");
        for (var index = 0; index < _batchSize; index++)
        {
            var start = index * TransportContract.MixedResultWidth;
            if (response.Results[start + TransportContract.MixedValueOffset] != UaStatusCodes.Good
                || response.Results[start + TransportContract.MixedMissingOffset] != UaStatusCodes.BadNodeIdUnknown
                || response.Results[start + TransportContract.MixedInvalidOffset] != UaStatusCodes.BadTypeMismatch)
                throw new InvalidOperationException("Mixed Write did not preserve every operation status.");
        }
        await ReadValuesAsync(iteration + 1, 0, cancellationToken);
    }

    /// <summary>错误读取只能携带对应状态和空值，禁止沿用前一个成功项的正文或时间戳。</summary>
    private static void RequireReadError(UaDataValue value, uint status)
    {
        if (value.StatusCode != status || value.Value is { Type: not UaBuiltInType.Null }
            || value.SourceTimestamp != null || value.ServerTimestamp != null)
            throw new InvalidOperationException("Mixed Read returned an incorrect error value.");
    }

    /// <summary>同一会话并发读取不同起点的完整批量，每个请求独立构造并核对全部响应，所有请求结束后才进入下一轮。</summary>
    private async ValueTask ReadConcurrentAsync(CancellationToken cancellationToken)
    {
        var pending = new Task[TransportContract.ReadConcurrency(_workload)];
        for (var lane = 0; lane < pending.Length; lane++)
            pending[lane] = ReadValuesAsync(0, lane, cancellationToken).AsTask();
        await Task.WhenAll(pending);
    }

    /// <summary>节点起点随并发分支变化，验证位置对应的值和时标，防止响应串线时仅数量相同而漏检。</summary>
    private async ValueTask ReadValuesAsync(int iteration, int offset, CancellationToken cancellationToken)
    {
        var reads = new ReadValueId[_batchSize];
        for (var index = 0; index < reads.Length; index++)
        {
            var nodeIndex = index + offset;
            if (nodeIndex >= _nodes.Length) nodeIndex -= _nodes.Length;
            reads[index] = new ReadValueId { NodeId = _nodes[nodeIndex], AttributeId = UaAttributeIds.Value };
        }
        var result = await _client.ReadAsync(new ReadRequest { TimestampsToReturn = TimestampsToReturn.Neither, NodesToRead = reads }, cancellationToken);
        Good(result.ResponseHeader.ServiceResult);
        if (result.Results?.Length != _batchSize) throw new InvalidOperationException("Read returned an incomplete batch.");
        for (var index = 0; index < result.Results.Length; index++)
        {
            var nodeIndex = index + offset;
            if (nodeIndex >= _nodes.Length) nodeIndex -= _nodes.Length;
            var value = result.Results[index];
            Good(value.StatusCode);
            if (value.Value is not { Type: UaBuiltInType.Double, IsArray: false } variant
                || variant.GetDouble() != VariableValue(iteration, nodeIndex)
                || value.SourceTimestamp != null || value.ServerTimestamp != null)
                throw new InvalidOperationException("Read did not preserve the complete expected scalar and timestamp contract.");
        }
    }

    /// <summary>在预热前通过标准 HistoryUpdate 建立真实归档，逐值核对提交状态。</summary>
    private async ValueTask PrepareHistoryAsync(ushort ns, CancellationToken cancellationToken)
    {
        if (HistoryContract.IsEvent(_workload))
        {
            await PrepareEventHistoryAsync(ns, cancellationToken);
            return;
        }
        if (_workload.StartsWith("Aggregate.", StringComparison.Ordinal))
            _aggregate = AggregateInputs.Get(_workload.Substring("Aggregate.".Length));
        _historyNode = new UaNodeId(_aggregate == null ? HistoryContract.NodeName : HistoryContract.AggregateNodeName, ns);
        if (HistoryContract.IsMutation(_workload)) return;
        var values = new UaDataValue[_aggregate == null ? HistoryContract.SampleCount : HistoryContract.AggregateSampleCount];
        for (var index = 0; index < values.Length; index++)
            values[index] = new UaDataValue(_aggregate == null ? UaVariant.FromDouble(HistoryContract.Value(index)) : UaVariant.FromInt32(index * 2),
                SourceTimestamp: HistoryContract.Origin.AddSeconds(_aggregate == null ? index : index * 2), ServerTimestamp: HistoryContract.Origin);
        var response = await _client.HistoryUpdateAsync(new HistoryUpdateRequest
        {
            HistoryUpdateDetails = new[]
            { UaMessageEncoding.EncodeExtension(new UpdateDataDetails { NodeId = _historyNode, PerformInsertReplace = PerformUpdateType.Insert, UpdateValues = values }) }
        }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        if (response.Results is not { Length: 1 } || response.Results[0].StatusCode != UaStatusCodes.Good
            || response.Results[0].OperationResults?.Length != values.Length)
            throw new InvalidOperationException("HistoryUpdate did not commit the complete source vector.");
        foreach (var status in response.Results[0].OperationResults!)
            if (status != UaStatusCodes.Good && status != UaStatusCodes.GoodEntryInserted)
                throw new InvalidOperationException("HistoryUpdate rejected a source sample.");
        if (HistoryContract.IsModified(_workload))
        {
            var cleared = await _client.HistoryUpdateAsync(new HistoryUpdateRequest
            {
                HistoryUpdateDetails = new[]
                { UaMessageEncoding.EncodeExtension(new DeleteRawModifiedDetails { NodeId = _historyNode, IsDeleteModified = true,
                    StartTime = HistoryContract.Origin, EndTime = HistoryContract.Origin.AddSeconds(HistoryContract.SampleCount) }) }
            }, cancellationToken);
            Good(cleared.ResponseHeader.ServiceResult);
            if (cleared.Results is not { Length: 1 } || cleared.Results[0].StatusCode is not (UaStatusCodes.Good or UaStatusCodes.BadNoData))
                throw new InvalidOperationException("History preparation did not clear the initial audit records.");
            for (var index = 0; index < values.Length; index++)
                values[index] = values[index] with { Value = UaVariant.FromDouble(HistoryContract.Value(index) + 1) };
            _historyChangedFrom = DateTime.UtcNow;
            var replaced = await _client.HistoryUpdateAsync(new HistoryUpdateRequest
            {
                HistoryUpdateDetails = new[]
                { UaMessageEncoding.EncodeExtension(new UpdateDataDetails { NodeId = _historyNode, PerformInsertReplace = PerformUpdateType.Replace,
                    UpdateValues = values }) }
            }, cancellationToken);
            _historyChangedTo = DateTime.UtcNow;
            Good(replaced.ResponseHeader.ServiceResult);
            if (replaced.Results is not { Length: 1 } || replaced.Results[0].StatusCode != UaStatusCodes.Good
                || replaced.Results[0].OperationResults?.Length != values.Length)
                throw new InvalidOperationException("History replacement did not commit the complete source vector.");
            foreach (var status in replaced.Results[0].OperationResults!)
                if (status != UaStatusCodes.Good && status != UaStatusCodes.GoodEntryReplaced)
                    throw new InvalidOperationException("History replacement rejected a source sample.");
        }
    }

    /// <summary>每轮真实更新都在计量窗内验证内容并清空归档，避免用不断增长的数据冒充稳定负载。</summary>
    private async ValueTask HistoryMutationAsync(int iteration, CancellationToken cancellationToken)
    {
        var workload = HistoryContract.MutationWorkload(_workload);
        var insert = workload == "HistoryInsertLifecycle";
        var upsert = workload == "HistoryUpsertLifecycle";
        var deleting = workload is "HistoryDeleteAtTimeLifecycle" or "HistoryDeleteRangeLifecycle";
        var values = new UaDataValue[_batchSize];
        for (var index = 0; index < values.Length; index++)
            values[index] = new UaDataValue(UaVariant.FromDouble(VariableValue(iteration, index)),
                SourceTimestamp: HistoryContract.Origin.AddSeconds(index), ServerTimestamp: HistoryContract.Origin);
        var existing = insert ? 0 : upsert ? _batchSize / 2 : _batchSize;
        if (existing > 0)
        {
            await UpdateHistoryDataAsync(existing == values.Length ? values : values.AsSpan(0, existing).ToArray(), PerformUpdateType.Insert, 0, cancellationToken);
            await DeleteHistoryRangeAsync(true, true, cancellationToken);
        }
        await InjectFaultAsync(cancellationToken);
        if (deleting)
        {
            if (workload == "HistoryDeleteAtTimeLifecycle")
            {
                var times = new DateTime[_batchSize];
                for (var index = 0; index < times.Length; index++) times[index] = HistoryContract.Origin.AddSeconds(index);
                var result = await SendHistoryUpdateAsync(new DeleteAtTimeDetails { NodeId = _historyNode, ReqTimes = times }, cancellationToken);
                if (result.StatusCode != UaStatusCodes.Good) throw new InvalidOperationException("History deletion failed.");
                RequireStatuses(result.OperationResults, _batchSize);
            }
            else await DeleteHistoryRangeAsync(false, false, cancellationToken);
            await VerifyHistoryEmptyAsync(false, cancellationToken);
            await VerifyHistoryDeletedAsync(iteration, cancellationToken);
        }
        else
        {
            if (!insert)
                for (var index = 0; index < values.Length; index++)
                    values[index] = values[index] with { Value = UaVariant.FromDouble(VariableValue(iteration, index) + 0.5) };
            await UpdateHistoryDataAsync(values, insert ? PerformUpdateType.Insert : upsert ? PerformUpdateType.Update : PerformUpdateType.Replace,
                existing, cancellationToken);
            var clearModified = workload == "HistoryDeleteModifiedLifecycle";
            if (clearModified) await DeleteHistoryRangeAsync(true, false, cancellationToken);
            await VerifyHistoryUpdatedAsync(iteration, !insert, clearModified ? 0 : existing, cancellationToken);
            await DeleteHistoryRangeAsync(false, false, cancellationToken);
        }
        await DeleteHistoryRangeAsync(true, false, cancellationToken);
        await VerifyHistoryEmptyAsync(false, cancellationToken);
        await VerifyHistoryEmptyAsync(true, cancellationToken);
    }

    /// <summary>发送一个标准历史更新并保留完整节点结果，具体模式负责验证逐值状态。</summary>
    private async ValueTask<HistoryUpdateResult> SendHistoryUpdateAsync(HistoryUpdateDetails details, CancellationToken cancellationToken)
    {
        var response = await _client.HistoryUpdateAsync(new HistoryUpdateRequest
        { HistoryUpdateDetails = new[] { UaExtensionObject.FromModel(details) } }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        if (response.Results is not { Length: 1 }) throw new InvalidOperationException("HistoryUpdate returned an incomplete node result.");
        return response.Results[0];
    }

    /// <summary>插入和替换接受标准成功表达；Upsert逐项区分原有值与新时间点，不能只检查整体Good。</summary>
    private async ValueTask UpdateHistoryDataAsync(UaDataValue[] values, PerformUpdateType mode, int existing, CancellationToken cancellationToken)
    {
        var result = await SendHistoryUpdateAsync(new UpdateDataDetails
        {
            NodeId = _historyNode,
            PerformInsertReplace = mode,
            UpdateValues = values
        }, cancellationToken);
        if (result.StatusCode != UaStatusCodes.Good || result.OperationResults?.Length != values.Length)
            throw new InvalidOperationException("History update returned an incomplete value result.");
        for (var index = 0; index < values.Length; index++)
        {
            var expected = mode == PerformUpdateType.Replace || mode == PerformUpdateType.Update && index < existing
                ? UaStatusCodes.GoodEntryReplaced : UaStatusCodes.GoodEntryInserted;
            var status = result.OperationResults[index];
            if (status != expected && (mode == PerformUpdateType.Update || status != UaStatusCodes.Good))
                throw new InvalidOperationException("History update changed the per-value insert or replace result.");
        }
    }

    /// <summary>清理同一有界时间范围；仅准备阶段清空初始审计时允许归档已经为空。</summary>
    private async ValueTask DeleteHistoryRangeAsync(bool modified, bool allowEmpty, CancellationToken cancellationToken)
    {
        var result = await SendHistoryUpdateAsync(new DeleteRawModifiedDetails
        {
            NodeId = _historyNode,
            IsDeleteModified = modified,
            StartTime = HistoryContract.Origin,
            EndTime = HistoryContract.Origin.AddSeconds(_batchSize)
        }, cancellationToken);
        if (result.StatusCode != UaStatusCodes.Good && (!allowEmpty || result.StatusCode is not (UaStatusCodes.GoodNoData or UaStatusCodes.BadNoData)))
            throw new InvalidOperationException("History range deletion failed.");
        if (result.OperationResults is { Length: > 0 } statuses)
        {
            if (statuses.Length != 1) throw new InvalidOperationException("History range deletion returned extra statuses.");
            if (statuses[0] != UaStatusCodes.Good && (!allowEmpty || statuses[0] is not (UaStatusCodes.GoodNoData or UaStatusCodes.BadNoData)))
                throw new InvalidOperationException("History range deletion did not remove its values.");
        }
    }

    /// <summary>更新后读取全部当前值，逐位检查修改标记，验证插入、替换及删除修改档案的可见副作用。</summary>
    private async ValueTask VerifyHistoryUpdatedAsync(int iteration, bool changed, int archived, CancellationToken cancellationToken)
    {
        var result = await ReadHistoryPageAsync(UaMessageEncoding.EncodeExtension(new ReadRawModifiedDetails
        { StartTime = HistoryContract.Origin, EndTime = HistoryContract.Origin.AddSeconds(_batchSize), NumValuesPerNode = (uint)_batchSize }),
            null, false, cancellationToken);
        if (HistoryContract.ConsumesValues(_workload))
        {
            VerifyUpdatedSequence(result, iteration, changed, archived, cancellationToken);
            return;
        }
        if (result.StatusCode != UaStatusCodes.Good || result.ContinuationPoint is { Length: > 0 }
            || UaMessageEncoding.DecodeExtension(result.HistoryData) is not HistoryData { DataValues: { } values } || values.Length != _batchSize)
            throw new InvalidOperationException("History update verification returned an incomplete range.");
        for (var index = 0; index < values.Length; index++)
            RequireUpdatedHistoryValue(values[index], iteration, index, changed, archived);
    }

    /// <summary>逐项消费当前页并在返回前核对完整数量，值验证与物化路径共用同一合同。</summary>
    private void VerifyUpdatedSequence(HistoryReadResult result, int iteration, bool changed, int archived, CancellationToken cancellationToken)
    {
        if (result.StatusCode != UaStatusCodes.Good || result.ContinuationPoint is { Length: > 0 })
            throw new InvalidOperationException("History update verification returned an incomplete range.");
        var count = UaProtocolCodec.ReadHistoryDataSequence(result.HistoryData,
            (index, value) => RequireUpdatedHistoryValue(value, iteration, index, changed, archived), cancellationToken: cancellationToken);
        if (count != _batchSize) throw new InvalidOperationException("History update verification returned an incomplete range.");
    }

    /// <summary>物化与逐项消费都验证相同的完整数值、双时间和修改标记，不因省去结果数组而降低验证强度。</summary>
    private void RequireUpdatedHistoryValue(UaDataValue value, int iteration, int index, bool changed, int archived)
    {
        var expected = index < archived ? UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.HistorianExtraData : UaStatusCodes.Good;
        if (value.StatusCode != expected || value.SourceTimestamp != HistoryContract.Origin.AddSeconds(index)
            || value.ServerTimestamp != HistoryContract.Origin || value.Value is not { Type: UaBuiltInType.Double, IsArray: false } variant
            || variant.GetDouble() != VariableValue(iteration, index) + (changed ? 0.5 : 0))
            throw new InvalidOperationException("History update verification changed value, time or modification flags.");
    }

    /// <summary>删除前的每个旧值必须留下对应Delete记录，不能以空的当前范围代替审计验证。</summary>
    private async ValueTask VerifyHistoryDeletedAsync(int iteration, CancellationToken cancellationToken)
    {
        var result = await ReadHistoryPageAsync(UaMessageEncoding.EncodeExtension(new ReadRawModifiedDetails
        {
            IsReadModified = true,
            StartTime = HistoryContract.Origin,
            EndTime = HistoryContract.Origin.AddSeconds(_batchSize),
            NumValuesPerNode = (uint)_batchSize
        }),
            null, false, cancellationToken);
        if (HistoryContract.ConsumesValues(_workload))
        {
            VerifyDeletedSequence(result, iteration, cancellationToken);
            return;
        }
        if (result.StatusCode != UaStatusCodes.Good || result.ContinuationPoint is { Length: > 0 }
            || UaMessageEncoding.DecodeExtension(result.HistoryData) is not HistoryModifiedData { DataValues: { } values, ModificationInfos: { } infos }
            || values.Length != _batchSize || infos.Length != _batchSize)
            throw new InvalidOperationException("History deletion lost its audit records.");
        for (var index = 0; index < values.Length; index++)
        {
            RequireDeletedHistoryValue(values[index], iteration, index);
            RequireDeletedHistoryInfo(infos[index].ModificationTime, infos[index].UpdateType);
        }
    }

    /// <summary>删除档案的值和修改记录按各自完整数量核对，失败页不会被当作成功处理。</summary>
    private void VerifyDeletedSequence(HistoryReadResult result, int iteration, CancellationToken cancellationToken)
    {
        if (result.StatusCode != UaStatusCodes.Good || result.ContinuationPoint is { Length: > 0 })
            throw new InvalidOperationException("History deletion lost its audit records.");
        var counts = UaProtocolCodec.ReadHistoryModifiedDataSequence(result.HistoryData,
            (index, value) => RequireDeletedHistoryValue(value, iteration, index),
            static (_, time, kind, _) => RequireDeletedHistoryInfo(time, kind), cancellationToken: cancellationToken);
        if (counts.DataValues != _batchSize || counts.ModificationInfos != _batchSize)
            throw new InvalidOperationException("History deletion lost its audit records.");
    }

    /// <summary>删除记录的旧值按位置验证，保留完整类型、品质和双时间。</summary>
    private void RequireDeletedHistoryValue(UaDataValue value, int iteration, int index)
    {
        if (value.SourceTimestamp != HistoryContract.Origin.AddSeconds(index) || value.ServerTimestamp != HistoryContract.Origin
            || value.StatusCode != UaStatusCodes.Good || value.Value is not { Type: UaBuiltInType.Double, IsArray: false } variant
            || variant.GetDouble() != VariableValue(iteration, index))
            throw new InvalidOperationException("History deletion changed a prior value or its audit association.");
    }

    /// <summary>每个删除条目的修改种类和提交时间都必须属于真实删除事务。</summary>
    private static void RequireDeletedHistoryInfo(DateTime time, HistoryUpdateType kind)
    {
        if (kind != HistoryUpdateType.Delete || time <= HistoryContract.Origin)
            throw new InvalidOperationException("History deletion changed a prior value or its audit association.");
    }

    /// <summary>每轮结束分别读取当前档案和修改档案，确保清理已生效且没有泄漏续点。</summary>
    private async ValueTask VerifyHistoryEmptyAsync(bool modified, CancellationToken cancellationToken)
    {
        var result = await ReadHistoryPageAsync(UaMessageEncoding.EncodeExtension(new ReadRawModifiedDetails
        {
            IsReadModified = modified,
            StartTime = HistoryContract.Origin,
            EndTime = HistoryContract.Origin.AddSeconds(_batchSize),
            NumValuesPerNode = (uint)_batchSize
        }),
            null, false, cancellationToken);
        if (HistoryContract.ConsumesValues(_workload))
        {
            VerifyEmptySequence(result, modified, cancellationToken);
            return;
        }
        var data = UaMessageEncoding.DecodeExtension(result.HistoryData);
        if (result.StatusCode != UaStatusCodes.GoodNoData || result.ContinuationPoint is { Length: > 0 }
            || (modified ? data is not HistoryModifiedData { DataValues.Length: 0, ModificationInfos.Length: 0 }
                : data is not HistoryData { DataValues.Length: 0 }))
            throw new InvalidOperationException("History cleanup left data or continuation state behind.");
    }

    /// <summary>清理后两个档案必须返回空数组，空引用、剩余值和残留续点分别拒绝。</summary>
    private static void VerifyEmptySequence(HistoryReadResult result, bool modified, CancellationToken cancellationToken)
    {
        if (result.StatusCode != UaStatusCodes.GoodNoData || result.ContinuationPoint is { Length: > 0 })
            throw new InvalidOperationException("History cleanup left data or continuation state behind.");
        if (modified)
        {
            var counts = UaProtocolCodec.ReadHistoryModifiedDataSequence(result.HistoryData,
                static (_, _) => throw new InvalidOperationException("History cleanup left a value."),
                static (_, _, _, _) => throw new InvalidOperationException("History cleanup left a record."), cancellationToken: cancellationToken);
            if (counts.DataValues != 0 || counts.ModificationInfos != 0)
                throw new InvalidOperationException("History cleanup left missing arrays.");
        }
        else if (UaProtocolCodec.ReadHistoryDataSequence(result.HistoryData,
            static (_, _) => throw new InvalidOperationException("History cleanup left a value."), cancellationToken: cancellationToken) != 0)
            throw new InvalidOperationException("History cleanup left a missing array.");
    }

    /// <summary>逐点核对历史值和完整品质位；原始精确值允许信息类型位缺省，分页消费全部续点。</summary>
    private async ValueTask ReadHistoryAsync(CancellationToken cancellationToken)
    {
        if (HistoryContract.IsEvent(_workload))
        {
            await ReadEventHistoryAsync(cancellationToken);
            return;
        }
        if (_aggregate is { } aggregate)
        {
            var response = await _client.HistoryReadAsync(new HistoryReadRequest
            {
                TimestampsToReturn = TimestampsToReturn.Both,
                HistoryReadDetails = UaMessageEncoding.EncodeExtension(new ReadProcessedDetails
                {
                    StartTime = HistoryContract.Origin,
                    EndTime = HistoryContract.Origin.AddMilliseconds(HistoryContract.AggregateInterval),
                    ProcessingInterval = HistoryContract.AggregateInterval,
                    AggregateType = new[] { aggregate.Function },
                    AggregateConfiguration = new AggregateConfiguration
                    {
                        UseServerCapabilitiesDefaults = false,
                        TreatUncertainAsBad = true,
                        PercentDataBad = 100,
                        PercentDataGood = 100
                    }
                }),
                NodesToRead = new[] { new HistoryReadValueId { NodeId = _historyNode } }
            }, cancellationToken);
            Good(response.ResponseHeader.ServiceResult);
            if (response.Results is not { Length: 1 } || response.Results[0].StatusCode != UaStatusCodes.Good
                || response.Results[0].ContinuationPoint is { Length: > 0 }
                || UaMessageEncoding.DecodeExtension(response.Results[0].HistoryData) is not HistoryData { DataValues: { Length: 1 } values })
                throw new InvalidOperationException("Aggregate returned an incomplete history result.");
            var value = values[0];
            if (value.Value is not { IsArray: false } variant || variant.Type != aggregate.Type || value.StatusCode != aggregate.Status
                || value.SourceTimestamp != HistoryContract.Origin.AddMilliseconds(aggregate.Milliseconds))
                throw new InvalidOperationException("Aggregate changed its expected type, quality or source time.");
            var number = aggregate.Type switch { UaBuiltInType.Int32 => variant.GetInt32(), UaBuiltInType.StatusCode => variant.GetStatusCode(), _ => variant.GetDouble() };
            if (!double.IsFinite(number) || Math.Abs(number - aggregate.Value) > 1e-12)
                throw new InvalidOperationException("Aggregate changed its expected numeric value.");
            return;
        }
        if (_workload is "HistoryAtTime" or "HistoryAtTimeExact" or "HistoryAtTimeMixed")
        {
            var times = new DateTime[_batchSize];
            for (var index = 0; index < times.Length; index++)
                times[index] = HistoryContract.Origin.AddMilliseconds(HistoryContract.TimeOffsetMilliseconds(_workload, index));
            var response = await _client.HistoryReadAsync(new HistoryReadRequest
            {
                TimestampsToReturn = TimestampsToReturn.Both,
                HistoryReadDetails = UaMessageEncoding.EncodeExtension(new ReadAtTimeDetails { ReqTimes = times, UseSimpleBounds = true }),
                NodesToRead = new[] { new HistoryReadValueId { NodeId = _historyNode } }
            }, cancellationToken);
            Good(response.ResponseHeader.ServiceResult);
            if (response.Results is not { Length: 1 } || response.Results[0].StatusCode != UaStatusCodes.Good
                || response.Results[0].ContinuationPoint is { Length: > 0 }
                || UaMessageEncoding.DecodeExtension(response.Results[0].HistoryData) is not HistoryData { DataValues: { } values }
                || values.Length != times.Length) throw new InvalidOperationException("At-time history returned an incomplete result.");
            for (var index = 0; index < values.Length; index++)
            {
                var value = values[index];
                var offset = HistoryContract.TimeOffsetMilliseconds(_workload, index);
                if (value.SourceTimestamp != times[index]) throw new InvalidOperationException("At-time history changed request ordering or source time.");
                if (offset < 0)
                {
                    if (value.StatusCode != UaStatusCodes.BadNoData || value.Value is not null
                        || value.ServerTimestamp is not null && value.ServerTimestamp != times[index])
                        throw new InvalidOperationException("At-time history changed the missing-value contract.");
                }
                else
                {
                    var exact = offset % 1000 == 0;
                    var status = exact ? value.StatusCode & ~UaStatusCodeMasks.DataValueInfoType : value.StatusCode;
                    if (status != (exact ? UaStatusCodes.Good : UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.HistorianInterpolated)
                        || value.Value is not { Type: UaBuiltInType.Double, IsArray: false } variant || variant.GetDouble() != offset / 500.0)
                        throw new InvalidOperationException($"At-time history changed type, value or quality: offset={offset}; status={value.StatusCode:X8}; value={value.Value}.");
                }
            }
            return;
        }
        if (_workload is "HistoryRelease" or "HistoryReuse")
        {
            await HistoryContinuationAsync(cancellationToken);
            return;
        }
        var reverse = _workload is "HistoryReverse" or "HistoryPagedReverse" or "HistoryBoundsReverse"
            or "HistoryModifiedReverse" or "HistoryModifiedPagedReverse";
        var bounds = _workload is "HistoryBounds" or "HistoryBoundsReverse";
        var modified = HistoryContract.IsModified(_workload);
        var total = _batchSize + (bounds ? 1 : 0);
        var details = UaMessageEncoding.EncodeExtension(new ReadRawModifiedDetails
        {
            StartTime = HistoryContract.Origin.AddSeconds(bounds ? (reverse ? _batchSize - 0.25 : 0.25) : reverse ? _batchSize - 1 : 0),
            EndTime = HistoryContract.Origin.AddSeconds(bounds ? (reverse ? 0.25 : _batchSize - 0.25) : reverse ? -1 : _batchSize),
            IsReadModified = modified,
            ReturnBounds = bounds,
            NumValuesPerNode = _workload is "HistoryPaged" or "HistoryPagedReverse" or "HistoryModifiedPaged" or "HistoryModifiedPagedReverse"
                ? HistoryContract.PageSize : (uint)total
        });
        byte[]? point = null;
        var count = 0;
        do
        {
            var result = await ReadHistoryPageAsync(details, point, false, cancellationToken);
            Good(result.StatusCode);
            var data = UaMessageEncoding.DecodeExtension(result.HistoryData);
            var values = data is HistoryData raw ? raw.DataValues : (data as HistoryModifiedData)?.DataValues;
            var infos = (data as HistoryModifiedData)?.ModificationInfos;
            if (values is not { Length: > 0 } || count + values.Length > total || modified != (data is HistoryModifiedData)
                || modified && infos?.Length != values.Length) throw new InvalidOperationException("Raw history returned an empty or oversized page.");
            var pageIndex = 0;
            foreach (var value in values)
            {
                var index = reverse ? total - count - 1 : count;
                if (value.Value is not { Type: UaBuiltInType.Double, IsArray: false } variant || variant.GetDouble() != HistoryContract.Value(index)
                    || value.SourceTimestamp != HistoryContract.Origin.AddSeconds(index) || value.ServerTimestamp != HistoryContract.Origin
                    || value.StatusCode != UaStatusCodes.Good) throw new InvalidOperationException("Raw history changed value, order, time or quality.");
                if (modified && (infos![pageIndex].UpdateType != HistoryUpdateType.Replace
                    || infos[pageIndex].ModificationTime < _historyChangedFrom || infos[pageIndex].ModificationTime > _historyChangedTo))
                    throw new InvalidOperationException("Modified history changed audit metadata or its association with an old value.");
                count++;
                pageIndex++;
            }
            point = result.ContinuationPoint;
            await InjectFaultAsync(cancellationToken);
            if (point is { Length: > 0 } && count >= total) throw new InvalidOperationException("Raw history retained an unexpected continuation point.");
        } while (point is { Length: > 0 });
        if (count != total) throw new InvalidOperationException("Raw history did not return the entire requested range.");
    }

    /// <summary>每次历史服务均核对服务头和节点结果数量，错误节点状态交给具体协议场景判断。</summary>
    private async ValueTask<HistoryReadResult> ReadHistoryPageAsync(UaExtensionObject details, byte[]? point, bool release, CancellationToken cancellationToken)
    {
        var response = await _client.HistoryReadAsync(new HistoryReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Both,
            HistoryReadDetails = details,
            ReleaseContinuationPoints = release,
            NodesToRead = new[] { new HistoryReadValueId { NodeId = _historyNode, ContinuationPoint = point } }
        }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        if (response.Results is not { Length: 1 }) throw new InvalidOperationException("HistoryRead returned an incomplete node result.");
        return response.Results[0];
    }

    /// <summary>释放和终页消费后重用原续点必须被拒绝，随后新查询须能再次完整读取。</summary>
    private async ValueTask HistoryContinuationAsync(CancellationToken cancellationToken)
    {
        var details = UaMessageEncoding.EncodeExtension(new ReadRawModifiedDetails
        {
            StartTime = HistoryContract.Origin,
            EndTime = HistoryContract.Origin.AddSeconds(_batchSize + 1),
            NumValuesPerNode = (uint)_batchSize
        });
        var first = await ReadHistoryPageAsync(details, null, false, cancellationToken);
        RequireContinuationValues(first, 0, _batchSize);
        if (first.ContinuationPoint is not { Length: > 0 } point) throw new InvalidOperationException("HistoryRead omitted a required continuation point.");
        var last = await ReadHistoryPageAsync(details, point, _workload == "HistoryRelease", cancellationToken);
        Good(last.StatusCode);
        if (last.ContinuationPoint is { Length: > 0 }) throw new InvalidOperationException("HistoryRead retained a released or exhausted continuation point.");
        if (_workload == "HistoryReuse") RequireContinuationValues(last, _batchSize, 1);
        var stale = await ReadHistoryPageAsync(details, point, false, cancellationToken);
        if (stale.StatusCode != UaStatusCodes.BadContinuationPointInvalid || stale.ContinuationPoint is { Length: > 0 })
            throw new InvalidOperationException("HistoryRead accepted a stale continuation point.");
        var recovered = await ReadHistoryPageAsync(details, null, false, cancellationToken);
        RequireContinuationValues(recovered, 0, _batchSize);
        if (recovered.ContinuationPoint is not { Length: > 0 } next) throw new InvalidOperationException("HistoryRead failed after rejecting a stale continuation point.");
        var completed = await ReadHistoryPageAsync(details, next, false, cancellationToken);
        RequireContinuationValues(completed, _batchSize, 1);
        if (completed.ContinuationPoint is { Length: > 0 }) throw new InvalidOperationException("HistoryRead did not complete its recovery query.");
    }

    /// <summary>游标场景也逐项消费完整业务值，避免只验证令牌存在而漏掉错页或重复页。</summary>
    private static void RequireContinuationValues(HistoryReadResult result, int start, int length)
    {
        Good(result.StatusCode);
        if (UaMessageEncoding.DecodeExtension(result.HistoryData) is not HistoryData { DataValues: { } values } || values.Length != length)
            throw new InvalidOperationException("History continuation returned an incorrect page length.");
        for (var index = 0; index < values.Length; index++)
            if (values[index].StatusCode != UaStatusCodes.Good || values[index].SourceTimestamp != HistoryContract.Origin.AddSeconds(start + index)
                || values[index].ServerTimestamp != HistoryContract.Origin || values[index].Value is not { Type: UaBuiltInType.Double, IsArray: false } value
                || value.GetDouble() != HistoryContract.Value(start + index))
                throw new InvalidOperationException("History continuation returned an incorrect value, time or quality.");
    }

    /// <summary>事件经标准HistoryUpdate归档，六个字段分别采用原生类型和稳定身份。</summary>
    private async ValueTask PrepareEventHistoryAsync(ushort ns, CancellationToken cancellationToken)
    {
        _historyNode = new UaNodeId(HistoryContract.EventNodeName, ns);
        _eventIds = new byte[HistoryContract.SampleCount][];
        _eventMessages = new string[_eventIds.Length];
        var rows = new HistoryEventFieldList[_eventIds.Length];
        for (var index = 0; index < rows.Length; index++)
        {
            _eventIds[index] = HistoryContract.EventId(index);
            _eventMessages[index] = HistoryContract.EventMessage(index);
            rows[index] = new HistoryEventFieldList
            {
                EventFields = new[]
            {
                new UaVariant(UaBuiltInType.ByteString, _eventIds[index]), new UaVariant(UaBuiltInType.NodeId, UaNodeIds.BaseEventType),
                new UaVariant(UaBuiltInType.NodeId, _historyNode), UaVariant.FromDateTime(HistoryContract.Origin.AddSeconds(index)),
                new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText(_eventMessages[index])), UaVariant.FromUInt16(HistoryContract.EventSeverity(index))
            }
            };
        }
        var result = await SendHistoryUpdateAsync(new UpdateEventDetails
        {
            NodeId = _historyNode,
            Filter = CreateEventFilter(),
            PerformInsertReplace = PerformUpdateType.Insert,
            EventData = rows
        }, cancellationToken);
        if (result.StatusCode != UaStatusCodes.Good || result.OperationResults?.Length != rows.Length)
            throw new InvalidOperationException("Event history did not commit the complete source vector.");
        foreach (var status in result.OperationResults)
            if (status != UaStatusCodes.GoodEntryInserted) throw new InvalidOperationException("Event history rejected a source event.");
    }

    /// <summary>归档及实时订阅共用六字段投影，过滤条件由各自业务负载设置。</summary>
    private static EventFilter CreateEventFilter() => new()
    {
        SelectClauses = new[]
        { EventField("EventId"), EventField("EventType"), EventField("SourceNode"),
            EventField("Time"), EventField("Message"), EventField("Severity") }
    };

    /// <summary>标准事件字段使用BaseEventType与Value常量定位，不通过格式化字符串反射访问。</summary>
    private static SimpleAttributeOperand EventField(string name) => new()
    {
        TypeDefinitionId = UaNodeIds.BaseEventType,
        AttributeId = UaAttributeIds.Value,
        BrowsePath = new[] { new UaQualifiedName(0, name) }
    };

    /// <summary>原始、分页、反向和过滤分别执行真实事件历史服务，空过滤页只能连同有效续点前进。</summary>
    private async ValueTask ReadEventHistoryAsync(CancellationToken cancellationToken)
    {
        var reverse = _workload is "HistoryEventsReverse" or "HistoryEventsPagedReverse" or "HistoryEventsFilteredReverse" or "HistoryEventsFilteredPagedReverse";
        var paged = _workload is "HistoryEventsPaged" or "HistoryEventsPagedReverse" or "HistoryEventsFilteredPaged" or "HistoryEventsFilteredPagedReverse"
            or "HistoryEventsConsumePaged";
        var filtered = _workload is "HistoryEventsFiltered" or "HistoryEventsFilteredPaged" or "HistoryEventsFilteredReverse" or "HistoryEventsFilteredPagedReverse";
        var filter = CreateEventFilter();
        if (filtered)
            filter.WhereClause = new ContentFilter
            {
                Elements = new[] { new ContentFilterElement
                { FilterOperator = FilterOperator.GreaterThanOrEqual, FilterOperands = new[]
                    { UaExtensionObject.FromModel(EventField("Severity")),
                        UaExtensionObject.FromModel(new LiteralOperand { Value = UaVariant.FromUInt16(HistoryContract.EventSeverityThreshold) }) } } }
            };
        var details = UaExtensionObject.FromModel(new ReadEventDetails
        {
            Filter = filter,
            StartTime = HistoryContract.Origin.AddSeconds(reverse ? _batchSize - 1 : 0),
            EndTime = HistoryContract.Origin.AddSeconds(reverse ? -1 : _batchSize),
            NumValuesPerNode = paged ? HistoryContract.PageSize : (uint)_batchSize
        });
        var total = filtered ? (_batchSize + 1) / 2 : _batchSize;
        byte[]? point = null;
        var count = 0;
        var pages = 0;
        do
        {
            var response = await _client.HistoryReadAsync(new HistoryReadRequest
            {
                TimestampsToReturn = TimestampsToReturn.Neither,
                HistoryReadDetails = details,
                NodesToRead = new[] { new HistoryReadValueId { NodeId = _historyNode, ContinuationPoint = point } }
            }, cancellationToken);
            Good(response.ResponseHeader.ServiceResult);
            if (response.Results is not { Length: 1 }) throw new InvalidOperationException("Event history returned an incomplete node result.");
            var result = response.Results[0];
            if (_workload is "HistoryEventsConsume" or "HistoryEventsConsumePaged")
            {
                count = ConsumeEventHistoryPage(result, count, total, cancellationToken);
            }
            else
            {
                if (UaMessageEncoding.DecodeExtension(result.HistoryData) is not HistoryEvent { Events: { } events }
                    || count + events.Length > total || result.StatusCode != UaStatusCodes.Good
                        && (result.StatusCode != UaStatusCodes.GoodNoData || events.Length != 0))
                    throw new InvalidOperationException("Event history returned an invalid page.");
                foreach (var item in events)
                {
                    var index = filtered ? (reverse ? (_batchSize - 1) / 2 * 2 - count * 2 : count * 2) : reverse ? _batchSize - count - 1 : count;
                    RequireEventHistoryFields(item.EventFields, index);
                    count++;
                }
            }
            point = result.ContinuationPoint;
            await InjectFaultAsync(cancellationToken);
            if (++pages > HistoryContract.SampleCount + 1) throw new InvalidOperationException("Event history did not finish within the source page bound.");
        } while (point is { Length: > 0 });
        if (count != total) throw new InvalidOperationException("Event history did not return every expected matching event.");
    }

    /// <summary>消费场景单独使用同步行回调，完整字段与物化场景共用校验，保留原有物化比较行。</summary>
    private int ConsumeEventHistoryPage(HistoryReadResult result, int count, int total, CancellationToken cancellationToken)
    {
        if (result.StatusCode is not (UaStatusCodes.Good or UaStatusCodes.GoodNoData))
            throw new InvalidOperationException("Event history returned an invalid page.");
        var rows = UaProtocolCodec.ReadHistoryEventSequence(result.HistoryData, (_, isNull, fields) =>
        {
            if (isNull || count >= total) throw new InvalidOperationException("Event history returned an invalid row count.");
            RequireEventHistoryFields(fields, count++);
        }, cancellationToken: cancellationToken);
        if (rows < 0 || result.StatusCode == UaStatusCodes.GoodNoData && rows != 0)
            throw new InvalidOperationException("Event history returned an invalid page.");
        return count;
    }

    /// <summary>核对事件全部六个字段的身份、顺序和静态类型，字段视图只在同步调用内读取。</summary>
    private void RequireEventHistoryFields(ReadOnlySpan<UaVariant> fields, int index)
    {
        if (fields.Length != 6 || fields[0] is not { Type: UaBuiltInType.ByteString, IsArray: false, Value: byte[] id }
            || !id.AsSpan().SequenceEqual(_eventIds[index])
            || fields[1] is not { Type: UaBuiltInType.NodeId, IsArray: false, Value: UaNodeId type } || type != UaNodeIds.BaseEventType
            || fields[2] is not { Type: UaBuiltInType.NodeId, IsArray: false, Value: UaNodeId source } || source != _historyNode
            || fields[3] is not { Type: UaBuiltInType.DateTime, IsArray: false } || fields[3].GetDateTime() != HistoryContract.Origin.AddSeconds(index)
            || fields[4] is not { Type: UaBuiltInType.LocalizedText, IsArray: false }
            || fields[4].GetLocalizedText().Text != _eventMessages[index] || fields[4].GetLocalizedText().Locale is not null
            || fields[5] is not { Type: UaBuiltInType.UInt16, IsArray: false } || fields[5].GetUInt16() != HistoryContract.EventSeverity(index))
            throw new InvalidOperationException("Event history changed its identity, order or projected field values.");
    }

    /// <summary>依次请求转移当前会话拥有的订阅和不存在的订阅，再实际更改原订阅的发布模式以核对归属。</summary>
    private async ValueTask VerifyTransferOwnershipAsync(int iteration, CancellationToken cancellationToken)
    {
        var response = await _client.TransferSubscriptionsAsync(new TransferSubscriptionsRequest
        { SubscriptionIds = [_subscription, uint.MaxValue], SendInitialValues = true }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        if (response.Results is not { Length: 2 } results || results[0].StatusCode != UaStatusCodes.BadNothingToDo
            || results[1].StatusCode != UaStatusCodes.BadSubscriptionIdInvalid
            || results[0].AvailableSequenceNumbers is { Length: > 0 } || results[1].AvailableSequenceNumbers is { Length: > 0 })
            throw new InvalidOperationException("Transfer returned an incorrect status, order or retransmission sequence.");
        var mode = await _client.SetPublishingModeAsync(new SetPublishingModeRequest
        { SubscriptionIds = [_subscription], PublishingEnabled = (iteration & 1) == 0 }, cancellationToken);
        Good(mode.ResponseHeader.ServiceResult);
        RequireStatuses(mode.Results, 1);
    }

    /// <summary>发现服务计入完整描述与策略遍历，不能仅测通道已连接或返回数组长度。</summary>
    private async ValueTask DiscoverAsync(CancellationToken cancellationToken)
    {
        if (_workload == "FindServers")
        {
            var response = await _client.FindServersAsync(new FindServersRequest(), cancellationToken);
            Good(response.ResponseHeader.ServiceResult);
            var found = false;
            foreach (var server in response.Servers ?? throw new InvalidOperationException("FindServers returned no descriptions."))
            {
                if (string.IsNullOrEmpty(server.ApplicationUri) || server.ApplicationName.Text == null)
                    throw new InvalidOperationException("FindServers returned an incomplete description.");
                if (server.ApplicationUri == TransportContract.ServerUri && server.DiscoveryUrls is { Length: > 0 }) found = true;
            }
            if (!found) throw new InvalidOperationException("FindServers omitted the running application.");
        }
        else
        {
            var response = await _client.GetEndpointsAsync(new GetEndpointsRequest(), cancellationToken);
            Good(response.ResponseHeader.ServiceResult);
            var found = false;
            foreach (var endpoint in response.Endpoints ?? throw new InvalidOperationException("GetEndpoints returned no descriptions."))
            {
                if (endpoint.Server.ApplicationUri != TransportContract.ServerUri || string.IsNullOrEmpty(endpoint.EndpointUrl))
                    throw new InvalidOperationException("GetEndpoints returned an incorrect application.");
                if (endpoint.SecurityMode != _mode || endpoint.SecurityPolicyUri != _settings.PolicyUri) continue;
                foreach (var token in endpoint.UserIdentityTokens ?? Array.Empty<UserTokenPolicy>())
                    if (token.TokenType == UserTokenType.Anonymous && !string.IsNullOrEmpty(token.PolicyId)) found = true;
            }
            if (!found) throw new InvalidOperationException("GetEndpoints omitted the declared anonymous policy.");
        }
    }

    /// <summary>先关闭原物理通道，再恢复同一会话和订阅，最后读取原模型证明业务可继续。</summary>
    private async ValueTask RecoverDisconnectedSessionAsync(CancellationToken cancellationToken)
    {
        var token = _client.AuthenticationToken;
        var endpoint = _client.Endpoint!.AbsoluteUri;
        using var recovery = _client.CaptureSessionRecovery();
        await _client.DisposeAsync();
        _client = _security?.CreateClient() ?? new UaClient { ApplicationUri = TransportContract.ClientUri, RequestedSessionTimeout = TransportContract.SessionTimeout, OperationTimeout = TransportContract.OperationTimeout };
        await _client.ConnectAsync(endpoint, cancellationToken);
        await _client.RecoverSessionAsync(recovery, cancellationToken);
        if (_client.AuthenticationToken != token)
            throw new InvalidOperationException("Disconnected recovery replaced the original session.");
        var mode = await _client.SetPublishingModeAsync(new SetPublishingModeRequest
        { SubscriptionIds = [_subscription], PublishingEnabled = false }, cancellationToken);
        Good(mode.ResponseHeader.ServiceResult);
        RequireStatuses(mode.Results, 1);
        await ReadValuesAsync(0, 0, cancellationToken);
    }

    /// <summary>真实断开原通道，离线产生两批变化，恢复原令牌后验证未确认通知及完整积压。</summary>
    private async ValueTask RecoverNotificationsAsync(int iteration, CancellationToken cancellationToken)
    {
        var token = _client.AuthenticationToken;
        var endpoint = _client.Endpoint!.AbsoluteUri;
        var original = _recoveryMessage ?? throw new InvalidOperationException("The unacknowledged recovery notification is missing.");
        using var recovery = _client.CaptureSessionRecovery();
        await _client.DisposeAsync();
        await WriteRecoveryBatchAsync(iteration * 2 + 1, cancellationToken);
        await WriteRecoveryBatchAsync(iteration * 2 + 2, cancellationToken);
        _client = _security?.CreateClient() ?? new UaClient { ApplicationUri = TransportContract.ClientUri, RequestedSessionTimeout = TransportContract.SessionTimeout, OperationTimeout = TransportContract.OperationTimeout };
        await _client.ConnectAsync(endpoint, cancellationToken);
        await _client.RecoverSessionAsync(recovery, cancellationToken);
        if (_client.AuthenticationToken != token)
            throw new InvalidOperationException("Recovery replaced the original session token.");
        var replay = await _client.RepublishAsync(new RepublishRequest
        { SubscriptionId = _subscription, RetransmitSequenceNumber = original.SequenceNumber }, cancellationToken);
        Good(replay.ResponseHeader.ServiceResult);
        VerifyReplay(original, replay.NotificationMessage);
        await ConsumeRecoveryBacklogAsync(iteration * 2 + 1, original.SequenceNumber, cancellationToken);
        await ReadValuesAsync(iteration * 2 + 2, 0, cancellationToken);
    }

    /// <summary>独立会话写入后通过业务方法等待原监控项真实读取本批值，再允许下一批变化。</summary>
    private async ValueTask WriteRecoveryBatchAsync(int valueIteration, CancellationToken cancellationToken)
    {
        var writes = new WriteValue[_batchSize];
        for (var index = 0; index < writes.Length; index++)
            writes[index] = new WriteValue
            {
                NodeId = _nodes[index],
                AttributeId = UaAttributeIds.Value,
                Value = new UaDataValue(UaVariant.FromDouble(VariableValue(valueIteration, index)))
            };
        var response = await _recoveryWriter!._client.WriteAsync(new WriteRequest { NodesToWrite = writes }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        RequireStatuses(response.Results, writes.Length);
        var barrier = await _recoveryWriter._client.CallAsync(new CallRequest
        {
            MethodsToCall = new[] { new CallMethodRequest
        {
            ObjectId = _calculator, MethodId = new UaNodeId(RecoverySampling.MethodName, _calculator.NamespaceIndex),
            InputArguments = new[] { UaVariant.FromInt32(valueIteration), UaVariant.FromInt32(_batchSize) }
        } }
        }, cancellationToken);
        Good(barrier.ResponseHeader.ServiceResult);
        if (barrier.Results is not { Length: 1 } || barrier.Results[0].StatusCode != UaStatusCodes.Good
            || barrier.Results[0].OutputArguments is not { Length: 1 } outputs || outputs[0].GetInt32() != _batchSize)
            throw new InvalidOperationException("The recovery sampling barrier did not confirm the complete batch.");
        // 已接纳的值须跨越下一个采样边界，避免连续写入被标准队列按同周期合并。
        await Task.Delay(MonitorContract.SampleDelay(TransportContract.PublishingInterval), cancellationToken);
    }

    /// <summary>逐句柄核对离线两次变化的顺序、值和类型，并验证原确认已移出重传目录。</summary>
    private async ValueTask ConsumeRecoveryBacklogAsync(int firstValue, uint previous, CancellationToken cancellationToken)
    {
        var counts = new int[_batchSize];
        var received = 0;
        var acknowledged = _sequence;
        for (var attempt = 0; received < _batchSize * 2 && attempt < TransportContract.MaximumPublishResponses; attempt++)
        {
            var response = await _client.PublishAsync(new PublishRequest
            {
                SubscriptionAcknowledgements = _sequence == 0 ? null : new[]
                { new SubscriptionAcknowledgement { SubscriptionId = _subscription, SequenceNumber = _sequence } }
            }, cancellationToken);
            Good(response.ResponseHeader.ServiceResult);
            RequireStatuses(response.Results, _sequence == 0 ? 0 : 1);
            if (response.SubscriptionId != _subscription || response.NotificationMessage.PublishTime == default)
                throw new InvalidOperationException("Recovery Publish changed notification ownership or time.");
            foreach (var available in response.AvailableSequenceNumbers ?? Array.Empty<uint>())
                if (available == acknowledged) throw new InvalidOperationException("An acknowledged notification remains retransmittable.");
            acknowledged = 0;
            _sequence = 0;
            var message = response.NotificationMessage;
            if (message.NotificationData is not { Length: > 0 }) continue;
            var expected = previous == uint.MaxValue ? 1 : previous + 1;
            if (message.SequenceNumber != expected) throw new InvalidOperationException("Recovery lost or duplicated a notification sequence.");
            foreach (var extension in message.NotificationData)
            {
                if (UaMessageEncoding.DecodeExtension(extension) is not DataChangeNotification { MonitoredItems: { } changes })
                    throw new InvalidOperationException("Recovery returned an unexpected notification type.");
                foreach (var item in changes)
                {
                    var index = checked((int)item.ClientHandle - 1);
                    if ((uint)index >= (uint)counts.Length || counts[index] >= 2)
                        throw new InvalidOperationException("Recovery returned an unknown or duplicate notification handle.");
                    Good(item.Value.StatusCode);
                    if (item.Value.Value is not { Type: UaBuiltInType.Double, IsArray: false } value
                        || value.GetDouble() != VariableValue(firstValue + counts[index], index)
                        || item.Value.SourceTimestamp != null || item.Value.ServerTimestamp != null)
                        throw new InvalidOperationException($"Recovery changed an offline value, order or timestamps: item={index}, position={counts[index]}, expected={VariableValue(firstValue + counts[index], index)}, actual={item.Value.Value}, source={item.Value.SourceTimestamp:O}, server={item.Value.ServerTimestamp:O}.");
                    counts[index]++;
                    received++;
                }
            }
            var replay = await _client.RepublishAsync(new RepublishRequest
            { SubscriptionId = _subscription, RetransmitSequenceNumber = message.SequenceNumber }, cancellationToken);
            Good(replay.ResponseHeader.ServiceResult);
            VerifyReplay(message, replay.NotificationMessage);
            previous = _sequence = message.SequenceNumber;
            acknowledged = _sequence;
            _recoveryMessage = message;
        }
        if (received != _batchSize * 2) throw new InvalidOperationException("Recovery did not deliver the complete offline backlog.");
    }

    /// <summary>独立新通道完成真实握手、端点服务和关闭，原业务会话继续保有其连接。</summary>
    private async ValueTask ChannelLifecycleAsync(CancellationToken cancellationToken)
    {
        await using var channel = _security?.CreateClient() ?? new UaClient { ApplicationUri = TransportContract.ClientUri, RequestedSessionTimeout = TransportContract.SessionTimeout, OperationTimeout = TransportContract.OperationTimeout };
        await channel.ConnectAsync(_client.Endpoint!.AbsoluteUri, cancellationToken);
        var endpoints = await channel.GetEndpointsAsync(new GetEndpointsRequest(), cancellationToken);
        Good(endpoints.ResponseHeader.ServiceResult);
        var found = false;
        foreach (var endpoint in endpoints.Endpoints ?? Array.Empty<EndpointDescription>())
            if (endpoint.SecurityPolicyUri == _settings.PolicyUri && endpoint.SecurityMode == _mode
                && endpoint.Server.ApplicationUri == TransportContract.ServerUri) found = true;
        if (!found) throw new InvalidOperationException("The new channel did not reach the declared server endpoint.");
    }

    /// <summary>在同一通道创建并关闭独立会话，实际读取分别证明新会话可用和原会话仍可用。</summary>
    private async ValueTask SessionLifecycleAsync(CancellationToken cancellationToken, TaskCompletionSource? faultReady = null)
    {
        var nonce = RandomNumberGenerator.GetBytes(TransportContract.SessionNonceLength);
        var created = await _client.CreateSessionTransport().CreateSessionAsync(new CreateSessionRequest
        {
            ClientDescription = new ApplicationDescription
            {
                ApplicationUri = TransportContract.ClientUri,
                ProductUri = TransportContract.ModelUri,
                ApplicationName = new UaLocalizedText(TransportContract.ClientUri),
                ApplicationType = ApplicationType.Client
            },
            EndpointUrl = _client.Endpoint!.AbsoluteUri,
            SessionName = TransportContract.ClientUri,
            ClientNonce = nonce,
            ClientCertificate = _security?.Certificate.ToArray(),
            // 故障合同包含三次真实通道操作，短会话须先覆盖恢复阶段再验证自然过期。
            RequestedSessionTimeout = _workload == "SessionExpiration" ? TransportContract.ExpiringSessionTimeout : TransportContract.SessionTimeout,
            MaxResponseMessageSize = TransportContract.MaximumMessageBytes
        }, cancellationToken);
        Good(created.ResponseHeader.ServiceResult);
        if (created.SessionId.IsNull || created.AuthenticationToken.IsNull || created.AuthenticationToken == _client.AuthenticationToken
            || !double.IsFinite(created.RevisedSessionTimeout) || created.RevisedSessionTimeout <= 0)
            throw new InvalidOperationException("CreateSession returned invalid session metadata.");
        var session = _client.CreateSessionTransport(created.AuthenticationToken);
        var expired = false;
        Exception? failure = null;
        try
        {
            UserTokenPolicy? selectedPolicy = null;
            foreach (var endpoint in created.ServerEndpoints ?? Array.Empty<EndpointDescription>())
            {
                if (endpoint.SecurityMode != _mode || endpoint.SecurityPolicyUri != _settings.PolicyUri) continue;
                foreach (var policy in endpoint.UserIdentityTokens ?? Array.Empty<UserTokenPolicy>())
                    if (policy.TokenType == Enum.Parse<UserTokenType>(_settings.Identity)) selectedPolicy = policy;
            }
            if (selectedPolicy == null || string.IsNullOrEmpty(selectedPolicy.PolicyId))
                throw new InvalidOperationException("CreateSession omitted the requested user policy.");
            var firstSignature = _security?.CreateClientSignature(created, nonce) ?? new SignatureData();
            var user = _security?.CreateUserToken(selectedPolicy, created.ServerNonce!)
                ?? (UaMessageEncoding.EncodeExtension(new AnonymousIdentityToken { PolicyId = selectedPolicy.PolicyId }), new SignatureData());
            var activated = await session.ActivateSessionAsync(new ActivateSessionRequest
            {
                ClientSignature = _security?.CreateClientSignature(created, nonce) ?? new SignatureData(),
                UserIdentityToken = user.Item1,
                UserTokenSignature = user.Item2
            }, cancellationToken);
            Good(activated.ResponseHeader.ServiceResult);
            if (_faultPending)
            {
                /// <summary>每次物理重连都用最新挑战恢复当前临时会话，保留其独立认证令牌。</summary>
                async ValueTask RecoverOwnedSessionAsync(CancellationToken token)
                {
                    session = _client.CreateSessionTransport(created.AuthenticationToken);
                    created.ServerNonce = activated.ServerNonce;
                    var identity = _security?.CreateUserToken(selectedPolicy, created.ServerNonce!)
                        ?? (UaMessageEncoding.EncodeExtension(new AnonymousIdentityToken { PolicyId = selectedPolicy.PolicyId }), new SignatureData());
                    activated = await session.ActivateSessionAsync(new ActivateSessionRequest
                    {
                        ClientSignature = _security?.CreateClientSignature(created, nonce) ?? new SignatureData(),
                        UserIdentityToken = identity.Item1,
                        UserTokenSignature = identity.Item2
                    }, token);
                    Good(activated.ResponseHeader.ServiceResult);
                }
                await InjectFaultAsync(cancellationToken, RecoverOwnedSessionAsync);
            }
            faultReady?.TrySetResult();
            await RequireSessionValueAsync(session, cancellationToken);
            if (_workload is "SessionShared4" or "SessionShared16" or "HostingLifecycle")
                await VerifySessionIsolationAsync(session, _client, _values, _file, cancellationToken);
            if (_workload == "SessionExpiration")
            {
                // 等待实际修订期限及一次维护周期，不能通过主动关闭冒充到期。
                await Task.Delay(TimeSpan.FromMilliseconds(created.RevisedSessionTimeout + 1100), cancellationToken);
                try
                {
                    await session.ReadAsync(new ReadRequest { NodesToRead = new[] { new ReadValueId { NodeId = _nodes[0], AttributeId = UaAttributeIds.Value } } }, cancellationToken);
                    throw new InvalidOperationException("The expired session still accepted a service request.");
                }
                catch (UaException exception) when (exception.StatusCode == UaStatusCodes.BadSessionIdInvalid
                    || exception.StatusCode == UaStatusCodes.BadSessionClosed)
                { expired = true; }
            }
            if (_workload is "SessionReactivation" or "AuthenticationGeneration")
            {
                var previous = created.ServerNonce;
                created.ServerNonce = activated.ServerNonce;
                if (_security != null && (created.ServerNonce is not { Length: >= TransportContract.SessionNonceLength }
                    || created.ServerNonce.AsSpan().SequenceEqual(previous)))
                    throw new InvalidOperationException("ActivateSession did not rotate its authentication challenge.");
                var nextUser = _security?.CreateUserToken(selectedPolicy, created.ServerNonce!)
                    ?? (UaMessageEncoding.EncodeExtension(new AnonymousIdentityToken { PolicyId = selectedPolicy.PolicyId }), new SignatureData());
                var reactivated = await session.ActivateSessionAsync(new ActivateSessionRequest
                {
                    ClientSignature = _security?.CreateClientSignature(created, nonce) ?? new SignatureData(),
                    UserIdentityToken = nextUser.Item1,
                    UserTokenSignature = nextUser.Item2
                }, cancellationToken);
                Good(reactivated.ResponseHeader.ServiceResult);
                if (_workload == "AuthenticationGeneration")
                {
                    if (_security == null) throw new InvalidOperationException("Authentication generation requires a protected identity.");
                    var rejected = false;
                    try { await session.ActivateSessionAsync(new ActivateSessionRequest { ClientSignature = firstSignature, UserIdentityToken = user.Item1, UserTokenSignature = user.Item2 }, cancellationToken); }
                    catch (UaException exception) when (exception.StatusCode == UaStatusCodes.BadApplicationSignatureInvalid
                        || exception.StatusCode == UaStatusCodes.BadIdentityTokenRejected
                        || exception.StatusCode == UaStatusCodes.BadUserSignatureInvalid
                        || exception.StatusCode == UaStatusCodes.BadNonceInvalid)
                    { rejected = true; }
                    if (!rejected) throw new InvalidOperationException("A stale authentication generation was accepted.");
                }
                await RequireSessionValueAsync(session, cancellationToken);
            }
        }
        catch (Exception error) { failure = error; throw; }
        finally
        {
            if (!expired)
            {
                using var cleanup = new CancellationTokenSource(TransportContract.OperationTimeout);
                try
                {
                    var closed = await session.CloseSessionAsync(new CloseSessionRequest { DeleteSubscriptions = true }, cleanup.Token);
                    Good(closed.ResponseHeader.ServiceResult);
                }
                // 清理失败不能覆盖真正的创建、恢复或过期验证错误。
                catch when (failure != null) { }
            }
        }
        await RequireSessionValueAsync(_client, cancellationToken);
    }

    /// <summary>同一连接的独立会话持有订阅、续点和文件句柄，其他会话必须拒绝使用且不能破坏原资源。</summary>
    internal static async ValueTask VerifySessionIsolationAsync(IUaServiceTransport owner, IUaServiceTransport other,
        UaNodeId values, UaNodeId file, CancellationToken cancellationToken)
    {
        var created = await owner.CreateSubscriptionAsync(new CreateSubscriptionRequest
        {
            RequestedPublishingInterval = TransportContract.PublishingInterval,
            RequestedLifetimeCount = TransportContract.SessionIsolationLifetime,
            RequestedMaxKeepAliveCount = TransportContract.SubscriptionKeepAlive,
            PublishingEnabled = false
        }, cancellationToken);
        Good(created.ResponseHeader.ServiceResult);
        var id = created.SubscriptionId;
        if (id == 0) throw new InvalidOperationException("The shared session subscription is missing.");
        byte[]? point = null;
        uint handle = 0;
        Exception? failure = null;
        try
        {
            var foreign = await other.SetPublishingModeAsync(new SetPublishingModeRequest { SubscriptionIds = new[] { id } }, cancellationToken);
            Good(foreign.ResponseHeader.ServiceResult);
            if (foreign.Results is not { Length: 1 } || foreign.Results[0] != UaStatusCodes.BadSubscriptionIdInvalid)
                throw new InvalidOperationException("A shared session accessed another session's subscription.");
            var browse = await owner.BrowseAsync(new BrowseRequest
            {
                RequestedMaxReferencesPerNode = 1,
                NodesToBrowse = new[] { new BrowseDescription { NodeId = values, BrowseDirection = BrowseDirection.Forward,
                    ReferenceTypeId = UaNodeIds.Organizes, ResultMask = (uint)BrowseResultMask.All } }
            }, cancellationToken);
            Good(browse.ResponseHeader.ServiceResult);
            if (browse.Results is not { Length: 1 }) throw new InvalidOperationException("The shared session browse response is incomplete.");
            Good(browse.Results[0].StatusCode);
            point = browse.Results[0].ContinuationPoint;
            if (point is not { Length: > 0 }) throw new InvalidOperationException("The shared session continuation point is missing.");
            var next = await other.BrowseNextAsync(new BrowseNextRequest { ContinuationPoints = new[] { point } }, cancellationToken);
            Good(next.ResponseHeader.ServiceResult);
            if (next.Results is not { Length: 1 } || next.Results[0].StatusCode != UaStatusCodes.BadContinuationPointInvalid)
                throw new InvalidOperationException("A shared session accessed another session's continuation point.");
            var opened = await owner.CallAsync(new CallRequest
            {
                MethodsToCall = new[] { new CallMethodRequest
                { ObjectId = file, MethodId = UaNodeIds.FileTypeOpen, InputArguments = new[] { UaVariant.FromByte(1) } } }
            }, cancellationToken);
            Good(opened.ResponseHeader.ServiceResult);
            if (opened.Results is not { Length: 1 }) throw new InvalidOperationException("The shared session file open result is incomplete.");
            Good(opened.Results[0].StatusCode);
            if (opened.Results[0].OutputArguments is not { Length: 1 } output)
                throw new InvalidOperationException("The shared session file handle is missing.");
            handle = output[0].GetUInt32();
            var access = await other.CallAsync(new CallRequest
            {
                MethodsToCall = new[] { new CallMethodRequest
                { ObjectId = file, MethodId = UaNodeIds.FileTypeGetPosition, InputArguments = new[] { UaVariant.FromUInt32(handle) } } }
            }, cancellationToken);
            Good(access.ResponseHeader.ServiceResult);
            if (access.Results is not { Length: 1 } || access.Results[0].StatusCode is not (UaStatusCodes.BadUserAccessDenied or UaStatusCodes.BadInvalidArgument or UaStatusCodes.BadInvalidState))
                throw new InvalidOperationException("A shared session accessed another session's file handle.");
            var own = await owner.CallAsync(new CallRequest
            {
                MethodsToCall = new[] { new CallMethodRequest
                { ObjectId = file, MethodId = UaNodeIds.FileTypeGetPosition, InputArguments = new[] { UaVariant.FromUInt32(handle) } } }
            }, cancellationToken);
            Good(own.ResponseHeader.ServiceResult);
            if (own.Results is not { Length: 1 }) throw new InvalidOperationException("The shared session file position result is incomplete.");
            Good(own.Results[0].StatusCode);
            if (own.Results[0].OutputArguments is not { Length: 1 } position || position[0].GetUInt64() != 0)
                throw new InvalidOperationException("Foreign access changed the owning session's file cursor.");
        }
        catch (Exception error) { failure = error; throw; }
        finally
        {
            try
            {
                using var cleanup = new CancellationTokenSource(TransportContract.OperationTimeout);
                try
                {
                    if (handle != 0)
                    {
                        var closed = await owner.CallAsync(new CallRequest
                        {
                            MethodsToCall = new[] { new CallMethodRequest
                            { ObjectId = file, MethodId = UaNodeIds.FileTypeClose, InputArguments = new[] { UaVariant.FromUInt32(handle) } } }
                        }, cleanup.Token);
                        Good(closed.ResponseHeader.ServiceResult);
                        if (closed.Results is not { Length: 1 }) throw new InvalidOperationException("The shared session file close result is incomplete.");
                        Good(closed.Results[0].StatusCode);
                    }
                }
                finally
                {
                    try
                    {
                        if (point != null)
                        {
                            var released = await owner.BrowseNextAsync(new BrowseNextRequest { ReleaseContinuationPoints = true, ContinuationPoints = new[] { point } }, cleanup.Token);
                            Good(released.ResponseHeader.ServiceResult);
                            if (released.Results is not { Length: 1 }) throw new InvalidOperationException("The shared session continuation release result is incomplete.");
                            Good(released.Results[0].StatusCode);
                        }
                    }
                    finally
                    {
                        var deleted = await owner.DeleteSubscriptionsAsync(new DeleteSubscriptionsRequest { SubscriptionIds = new[] { id } }, cleanup.Token);
                        Good(deleted.ResponseHeader.ServiceResult);
                        RequireStatuses(deleted.Results, 1);
                    }
                }
            }
            // 清理仍全部执行，次生错误记录到日志但不能覆盖首个业务异常。
            catch (Exception cleanupError) when (failure != null) { Console.Error.WriteLine(cleanupError); }
        }
    }

    /// <summary>从指定认证上下文读取同一变量，防止仅创建空会话而未验证真实服务调用。</summary>
    private async ValueTask RequireSessionValueAsync(IUaServiceTransport session, CancellationToken cancellationToken)
    {
        var response = await session.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { new ReadValueId { NodeId = _nodes[0], AttributeId = UaAttributeIds.Value } }
        }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        if (response.Results is not { Length: 1 } || response.Results[0].StatusCode != UaStatusCodes.Good
            || response.Results[0].Value is not { Type: UaBuiltInType.Double, IsArray: false } value || value.GetDouble() != VariableValue(0, 0)
            || response.Results[0].SourceTimestamp is not null || response.Results[0].ServerTimestamp is not null)
            throw new InvalidOperationException("Session lifecycle read returned an incorrect value or metadata.");
    }

    /// <summary>创建真实订阅并核对服务端修订，返回身份只属于当前会话。</summary>
    private async ValueTask<uint> CreateSubscriptionAsync(bool publishing, CancellationToken cancellationToken)
    {
        var response = await _client.CreateSubscriptionAsync(new CreateSubscriptionRequest
        {
            RequestedPublishingInterval = TransportContract.PublishingInterval,
            RequestedLifetimeCount = TransportContract.SubscriptionLifetime,
            RequestedMaxKeepAliveCount = TransportContract.SubscriptionKeepAlive,
            PublishingEnabled = publishing,
            MaxNotificationsPerPublish = (uint)_batchSize
        }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        if (response.SubscriptionId == 0 || !double.IsFinite(response.RevisedPublishingInterval) || response.RevisedPublishingInterval <= 0
            || response.RevisedMaxKeepAliveCount == 0 || response.RevisedLifetimeCount < (ulong)response.RevisedMaxKeepAliveCount * 3)
            throw new InvalidOperationException("CreateSubscription returned invalid revised parameters.");
        return response.SubscriptionId;
    }

    /// <summary>创建、修改、停用、启用及删除均在样本内完成，生命周期成本不移入准备阶段。</summary>
    private async ValueTask SubscriptionLifecycleAsync(CancellationToken cancellationToken)
    {
        var id = await CreateSubscriptionAsync(false, cancellationToken);
        try
        {
            await InjectFaultAsync(cancellationToken);
            var modified = await _client.ModifySubscriptionAsync(new ModifySubscriptionRequest
            {
                SubscriptionId = id,
                RequestedPublishingInterval = TransportContract.PublishingInterval * 2,
                RequestedLifetimeCount = TransportContract.SubscriptionLifetime,
                RequestedMaxKeepAliveCount = TransportContract.SubscriptionKeepAlive,
                MaxNotificationsPerPublish = 1
            }, cancellationToken);
            Good(modified.ResponseHeader.ServiceResult);
            if (!double.IsFinite(modified.RevisedPublishingInterval) || modified.RevisedPublishingInterval <= 0
                || modified.RevisedMaxKeepAliveCount == 0 || modified.RevisedLifetimeCount < (ulong)modified.RevisedMaxKeepAliveCount * 3)
                throw new InvalidOperationException("ModifySubscription returned invalid revised parameters.");
            foreach (var enabled in new[] { true, false })
            {
                var mode = await _client.SetPublishingModeAsync(new SetPublishingModeRequest
                { SubscriptionIds = new[] { id }, PublishingEnabled = enabled }, cancellationToken);
                Good(mode.ResponseHeader.ServiceResult);
                RequireStatuses(mode.Results, 1);
            }
        }
        finally
        {
            var deleted = await _client.DeleteSubscriptionsAsync(new DeleteSubscriptionsRequest { SubscriptionIds = new[] { id } }, cancellationToken);
            Good(deleted.ResponseHeader.ServiceResult);
            RequireStatuses(deleted.Results, 1);
        }
    }

    /// <summary>批量监控项使用位置加一的稳定句柄，创建响应逐项验证身份和修订。</summary>
    private async ValueTask<uint[]> CreateMonitoredItemsAsync(MonitoringMode mode, CancellationToken cancellationToken)
    {
        var items = new MonitoredItemCreateRequest[_batchSize];
        for (var index = 0; index < items.Length; index++)
            items[index] = new MonitoredItemCreateRequest
            {
                ItemToMonitor = new ReadValueId
                { NodeId = _nodes[index], AttributeId = UaAttributeIds.Value },
                MonitoringMode = mode,
                RequestedParameters = new MonitoringParameters
                {
                    ClientHandle = (uint)index + 1,
                    SamplingInterval = _workload == "RecoveryNotifications" ? TransportContract.PublishingInterval : 0,
                    QueueSize = _workload == "RecoveryNotifications" ? 4u : 1u,
                    DiscardOldest = true
                }
            };
        var response = await _client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
        { SubscriptionId = _subscription, TimestampsToReturn = TimestampsToReturn.Neither, ItemsToCreate = items }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        if (response.Results?.Length != _batchSize) throw new InvalidOperationException("CreateMonitoredItems returned an incomplete batch.");
        var ids = new uint[_batchSize];
        var unique = new HashSet<uint>();
        for (var index = 0; index < ids.Length; index++)
        {
            var result = response.Results[index];
            Good(result.StatusCode);
            if (result.MonitoredItemId == 0 || !double.IsFinite(result.RevisedSamplingInterval)
                || result.RevisedSamplingInterval < 0 || result.RevisedQueueSize == 0)
                throw new InvalidOperationException("CreateMonitoredItems returned invalid revised parameters.");
            if (_workload == "RecoveryNotifications" && (result.RevisedSamplingInterval != TransportContract.PublishingInterval || result.RevisedQueueSize < 4))
                throw new InvalidOperationException("Recovery requires the declared sampling interval and the complete offline queue.");
            ids[index] = result.MonitoredItemId;
            if (!unique.Add(ids[index])) throw new InvalidOperationException("CreateMonitoredItems reused an active identity.");
        }
        return ids;
    }

    /// <summary>单次样本包含批量创建、修改、两种模式切换、触发链接增删和删除。</summary>
    private async ValueTask MonitoredItemLifecycleAsync(CancellationToken cancellationToken)
    {
        var ids = await CreateMonitoredItemsAsync(MonitoringMode.Disabled, cancellationToken);
        try
        {
            await InjectFaultAsync(cancellationToken);
            var items = new MonitoredItemModifyRequest[ids.Length];
            for (var index = 0; index < ids.Length; index++)
                items[index] = new MonitoredItemModifyRequest
                {
                    MonitoredItemId = ids[index],
                    RequestedParameters = new MonitoringParameters
                    { ClientHandle = (uint)index + 1, SamplingInterval = TransportContract.PublishingInterval, QueueSize = 2, DiscardOldest = true }
                };
            var modified = await _client.ModifyMonitoredItemsAsync(new ModifyMonitoredItemsRequest
            { SubscriptionId = _subscription, TimestampsToReturn = TimestampsToReturn.Neither, ItemsToModify = items }, cancellationToken);
            Good(modified.ResponseHeader.ServiceResult);
            if (modified.Results?.Length != ids.Length) throw new InvalidOperationException("ModifyMonitoredItems returned an incomplete batch.");
            foreach (var result in modified.Results)
            {
                Good(result.StatusCode);
                if (result.RevisedQueueSize == 0 || result.RevisedSamplingInterval < 0 || !double.IsFinite(result.RevisedSamplingInterval))
                    throw new InvalidOperationException("ModifyMonitoredItems returned invalid revised parameters.");
            }
            foreach (var mode in new[] { MonitoringMode.Sampling, MonitoringMode.Disabled })
            {
                var changed = await _client.SetMonitoringModeAsync(new SetMonitoringModeRequest
                { SubscriptionId = _subscription, MonitoredItemIds = ids, MonitoringMode = mode }, cancellationToken);
                Good(changed.ResponseHeader.ServiceResult);
                RequireStatuses(changed.Results, ids.Length);
            }
            if (ids.Length > 1)
            {
                var links = ids.AsSpan(1).ToArray();
                var added = await _client.SetTriggeringAsync(new SetTriggeringRequest
                { SubscriptionId = _subscription, TriggeringItemId = ids[0], LinksToAdd = links }, cancellationToken);
                Good(added.ResponseHeader.ServiceResult);
                RequireStatuses(added.AddResults, links.Length);
                var removed = await _client.SetTriggeringAsync(new SetTriggeringRequest
                { SubscriptionId = _subscription, TriggeringItemId = ids[0], LinksToRemove = links }, cancellationToken);
                Good(removed.ResponseHeader.ServiceResult);
                RequireStatuses(removed.RemoveResults, links.Length);
            }
        }
        finally
        {
            var deleted = await _client.DeleteMonitoredItemsAsync(new DeleteMonitoredItemsRequest
            { SubscriptionId = _subscription, MonitoredItemIds = ids }, cancellationToken);
            Good(deleted.ResponseHeader.ServiceResult);
            RequireStatuses(deleted.Results, ids.Length);
        }
    }

    /// <summary>消费本轮全部独立句柄和值，逐次确认；重传直接比较原通知正文，不为校验重复编码。</summary>
    private async ValueTask ConsumeChangesAsync(int iteration, CancellationToken cancellationToken)
    {
        var seen = new bool[_batchSize];
        var count = 0;
        for (var attempt = 0; count < seen.Length && attempt < TransportContract.MaximumPublishResponses; attempt++)
        {
            var response = await _client.PublishAsync(new PublishRequest
            {
                SubscriptionAcknowledgements = _sequence == 0 ? null : new[]
                { new SubscriptionAcknowledgement { SubscriptionId = _subscription, SequenceNumber = _sequence } }
            }, cancellationToken);
            Good(response.ResponseHeader.ServiceResult);
            RequireStatuses(response.Results, _sequence == 0 ? 0 : 1);
            if (response.SubscriptionId != _subscription || response.NotificationMessage.SequenceNumber == 0 || response.NotificationMessage.PublishTime == default)
                throw new InvalidOperationException("Publish returned incorrect notification metadata.");
            _sequence = 0;
            var message = response.NotificationMessage;
            if (message.NotificationData is not { Length: > 0 }) continue;
            foreach (var extension in message.NotificationData)
            {
                if (UaMessageEncoding.DecodeExtension(extension) is not DataChangeNotification { MonitoredItems: { } changes })
                    throw new InvalidOperationException("Publish returned an unexpected notification type.");
                foreach (var item in changes)
                {
                    var index = checked((int)item.ClientHandle - 1);
                    if ((uint)index >= (uint)seen.Length || seen[index]) throw new InvalidOperationException("Publish returned an unknown or duplicate handle.");
                    Good(item.Value.StatusCode);
                    if (item.Value.Value is not { Type: UaBuiltInType.Double, IsArray: false } value
                        || value.GetDouble() != VariableValue(iteration, index)
                        || item.Value.SourceTimestamp != null || item.Value.ServerTimestamp != null)
                        throw new InvalidOperationException($"Publish did not preserve the complete changed value: workload={_workload}, item={index}, expected={VariableValue(iteration, index)}, actual={item.Value.Value}, source={item.Value.SourceTimestamp:O}, server={item.Value.ServerTimestamp:O}.");
                    seen[index] = true;
                    count++;
                }
            }
            if (_workload == "DataChangeRepublish")
            {
                var replay = await _client.RepublishAsync(new RepublishRequest
                { SubscriptionId = _subscription, RetransmitSequenceNumber = message.SequenceNumber }, cancellationToken);
                Good(replay.ResponseHeader.ServiceResult);
                VerifyReplay(message, replay.NotificationMessage);
            }
            if (_workload == "RecoveryNotifications" || PersistenceContract.IsWorkload(_workload)) _recoveryMessage = message;
            _sequence = message.SequenceNumber;
        }
        if (count != seen.Length) throw new InvalidOperationException("Publish did not deliver the complete changed batch.");
    }

    /// <summary>只订阅事件来源的EventNotifier，明确设置队列及真实服务端过滤。</summary>
    private async ValueTask CreateEventMonitorAsync(CancellationToken cancellationToken)
    {
        var filter = CreateEventFilter();
        if (_workload == "EventsFiltered")
            filter.WhereClause = new ContentFilter
            {
                Elements = new[] { new ContentFilterElement
                { FilterOperator = FilterOperator.GreaterThanOrEqual, FilterOperands = new[]
                    { UaMessageEncoding.EncodeExtension(EventField("Severity")),
                        UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = UaVariant.FromUInt16(TransportContract.EventThreshold) }) } } }
            };
        var response = await _client.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
        {
            SubscriptionId = _subscription,
            TimestampsToReturn = TimestampsToReturn.Neither,
            ItemsToCreate = new[] { new MonitoredItemCreateRequest
            {
                ItemToMonitor = new ReadValueId { NodeId = _eventSource, AttributeId = UaAttributeIds.EventNotifier },
                MonitoringMode = MonitoringMode.Reporting, RequestedParameters = new MonitoringParameters
                {
                    ClientHandle = TransportContract.EventClientHandle, QueueSize = TransportContract.NotificationQueueCapacity,
                    DiscardOldest = true, Filter = UaMessageEncoding.EncodeExtension(filter)
                }
            } }
        }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        if (response.Results is not { Length: 1 } || response.Results[0].StatusCode != UaStatusCodes.Good
            || response.Results[0].MonitoredItemId == 0 || response.Results[0].RevisedQueueSize < _batchSize)
            throw new InvalidOperationException("The event monitor did not preserve the requested queue capacity.");
    }

    /// <summary>真实Call触发当前迭代事件，确认生成数量后再消费独立Publish响应。</summary>
    private async ValueTask ReportEventsAsync(int iteration, CancellationToken cancellationToken)
    {
        var filtered = _workload == "EventsFiltered";
        var response = await _client.CallAsync(new CallRequest
        {
            MethodsToCall = new[] { new CallMethodRequest
        {
            ObjectId = _eventSource, MethodId = _raiseEvents, InputArguments = new[]
                { UaVariant.FromInt32(iteration), UaVariant.FromInt32(_batchSize), UaVariant.FromBoolean(filtered) }
        } }
        }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        if (response.Results is not { Length: 1 } || response.Results[0].StatusCode != UaStatusCodes.Good
            || response.Results[0].OutputArguments is not { Length: 1 } outputs
            || outputs[0].Type != UaBuiltInType.Int32 || outputs[0].IsArray
            || outputs[0].GetInt32() != (filtered ? _batchSize * 2 : _batchSize))
            throw new InvalidOperationException("The event method did not generate the complete batch.");
    }

    /// <summary>逐项核对事件身份、顺序和六个字段，过滤及重传不能丢失或重排事件。</summary>
    private async ValueTask ConsumeEventsAsync(int iteration, CancellationToken cancellationToken)
    {
        var count = 0;
        for (var attempt = 0; count < _batchSize && attempt < TransportContract.MaximumPublishResponses; attempt++)
        {
            var response = await _client.PublishAsync(new PublishRequest
            {
                SubscriptionAcknowledgements = _sequence == 0 ? null : new[]
                { new SubscriptionAcknowledgement { SubscriptionId = _subscription, SequenceNumber = _sequence } }
            }, cancellationToken);
            Good(response.ResponseHeader.ServiceResult);
            RequireStatuses(response.Results, _sequence == 0 ? 0 : 1);
            var message = response.NotificationMessage;
            if (response.SubscriptionId != _subscription || message.SequenceNumber == 0 || message.PublishTime == default)
                throw new InvalidOperationException("Publish returned incorrect event metadata.");
            _sequence = 0;
            if (message.NotificationData is not { Length: > 0 }) continue;
            foreach (var extension in message.NotificationData)
            {
                if (UaMessageEncoding.DecodeExtension(extension) is not EventNotificationList { Events: { } events })
                    throw new InvalidOperationException("Publish returned an unexpected event notification.");
                foreach (var value in events)
                {
                    var index = _workload == "EventsFiltered" ? count * 2 : count;
                    if (count >= _batchSize || value.ClientHandle != TransportContract.EventClientHandle || value.EventFields is not { Length: 6 } fields
                        || fields[0] is not { Type: UaBuiltInType.ByteString, IsArray: false, Value: byte[] id }
                        || !TransportContract.MatchesEventId(id, iteration, index)
                        || fields[1] is not { Type: UaBuiltInType.NodeId, IsArray: false, Value: UaNodeId type } || type != UaNodeIds.BaseEventType
                        || fields[2] is not { Type: UaBuiltInType.NodeId, IsArray: false, Value: UaNodeId source } || source != _eventSource
                        || fields[3].Type != UaBuiltInType.DateTime || fields[3].IsArray || fields[3].GetDateTime() != TransportContract.EventTime(iteration, index)
                        || fields[4].Type != UaBuiltInType.LocalizedText || fields[4].IsArray
                        || fields[4].GetLocalizedText().Text != _eventMessages[index] || fields[4].GetLocalizedText().Locale != null
                        || fields[5].Type != UaBuiltInType.UInt16 || fields[5].IsArray || fields[5].GetUInt16() != TransportContract.EventHighSeverity)
                        throw new InvalidOperationException("Publish changed event identity, order, filtering or fields.");
                    count++;
                }
            }
            if (_workload == "EventsRepublish")
            {
                var replay = await _client.RepublishAsync(new RepublishRequest
                { SubscriptionId = _subscription, RetransmitSequenceNumber = message.SequenceNumber }, cancellationToken);
                Good(replay.ResponseHeader.ServiceResult);
                VerifyReplay(message, replay.NotificationMessage);
            }
            _sequence = message.SequenceNumber;
        }
        if (count != _batchSize) throw new InvalidOperationException("Publish did not deliver the complete event batch.");
    }

    /// <summary>数据变更与事件重传共用原消息完整核对，重新报告同值消息不能替代缓存重传。</summary>
    private static void VerifyReplay(NotificationMessage message, NotificationMessage actual)
    {
        var originalData = message.NotificationData!;
        if (actual.SequenceNumber != message.SequenceNumber || actual.PublishTime != message.PublishTime
            || actual.NotificationData?.Length != originalData.Length)
            throw new InvalidOperationException("Republish changed the original notification.");
        var context = new UaValueOperationContext();
        for (var index = 0; index < originalData.Length; index++)
            if (!UaValueOperations.ContentEquals(ref context, originalData[index], actual.NotificationData[index]))
                throw new InvalidOperationException("Republish changed the original notification body.");
    }

    /// <summary>逐项结果要求数量准确且全部为精确 Good，空响应只在未请求任何项时成立。</summary>
    private static void RequireStatuses(uint[]? statuses, int count)
    {
        if ((statuses?.Length ?? 0) != count) throw new InvalidOperationException("A service returned an incomplete status array.");
        if (statuses != null) foreach (var status in statuses) Good(status);
    }

    /// <summary>创建变量、验证初值、增加及删除引用、删除变量并确认不存在，均经真实服务执行。</summary>
    private async ValueTask NodeLifecycleAsync(int iteration, CancellationToken cancellationToken)
    {
        var nodes = new AddNodesItem[_batchSize];
        for (var index = 0; index < nodes.Length; index++)
            nodes[index] = new AddNodesItem
            {
                ParentNodeId = new UaExpandedNodeId(_calculator),
                ReferenceTypeId = UaNodeIds.HasComponent,
                RequestedNewNodeId = new UaExpandedNodeId(_managedNodes[index]),
                BrowseName = new UaQualifiedName(_calculator.NamespaceIndex, _names[index]),
                NodeClass = NodeClass.Variable,
                TypeDefinition = new UaExpandedNodeId(UaNodeIds.BaseDataVariableType),
                NodeAttributes = UaMessageEncoding.EncodeExtension(new VariableAttributes
                {
                    SpecifiedAttributes = (uint)(NodeAttributesMask.DisplayName | NodeAttributesMask.Value | NodeAttributesMask.DataType
                        | NodeAttributesMask.ValueRank | NodeAttributesMask.AccessLevel | NodeAttributesMask.UserAccessLevel),
                    DisplayName = new UaLocalizedText(_names[index]),
                    DataType = UaNodeIds.Double,
                    ValueRank = UaValueRanks.Scalar,
                    Value = UaVariant.FromDouble(VariableValue(iteration, index)),
                    AccessLevel = (byte)(AccessLevelType.CurrentRead | AccessLevelType.CurrentWrite),
                    UserAccessLevel = (byte)(AccessLevelType.CurrentRead | AccessLevelType.CurrentWrite)
                })
            };
        var created = await _client.AddNodesAsync(new AddNodesRequest { NodesToAdd = nodes }, cancellationToken);
        Good(created.ResponseHeader.ServiceResult);
        if (created.Results?.Length != nodes.Length) throw new InvalidOperationException("AddNodes returned an incomplete batch.");
        for (var index = 0; index < nodes.Length; index++)
        {
            Good(created.Results[index].StatusCode);
            if (created.Results[index].AddedNodeId != _managedNodes[index]) throw new InvalidOperationException("AddNodes changed a requested identity.");
        }
        var additions = new AddReferencesItem[_batchSize];
        var removals = new DeleteReferencesItem[_batchSize];
        var deletes = new DeleteNodesItem[_batchSize];
        var reads = new ReadValueId[_batchSize];
        for (var index = 0; index < nodes.Length; index++)
        {
            additions[index] = new AddReferencesItem
            {
                SourceNodeId = _values,
                ReferenceTypeId = UaNodeIds.Organizes,
                IsForward = true,
                TargetNodeId = new UaExpandedNodeId(_managedNodes[index]),
                TargetNodeClass = NodeClass.Variable
            };
            removals[index] = new DeleteReferencesItem
            {
                SourceNodeId = _values,
                ReferenceTypeId = UaNodeIds.Organizes,
                IsForward = true,
                TargetNodeId = new UaExpandedNodeId(_managedNodes[index]),
                DeleteBidirectional = true
            };
            deletes[index] = new DeleteNodesItem { NodeId = _managedNodes[index], DeleteTargetReferences = true };
            reads[index] = new ReadValueId { NodeId = _managedNodes[index], AttributeId = UaAttributeIds.Value };
        }
        var values = await _client.ReadAsync(new ReadRequest { NodesToRead = reads, TimestampsToReturn = TimestampsToReturn.Neither }, cancellationToken);
        Good(values.ResponseHeader.ServiceResult);
        if (values.Results?.Length != _batchSize) throw new InvalidOperationException("Managed read returned an incomplete batch.");
        for (var index = 0; index < _batchSize; index++)
        {
            Good(values.Results[index].StatusCode);
            if (values.Results[index].Value is not { Type: UaBuiltInType.Double, IsArray: false } value
                || value.GetDouble() != VariableValue(iteration, index))
                throw new InvalidOperationException("AddNodes did not preserve the declared Double value.");
        }
        var added = await _client.AddReferencesAsync(new AddReferencesRequest { ReferencesToAdd = additions }, cancellationToken);
        Good(added.ResponseHeader.ServiceResult);
        RequireStatuses(added.Results, additions.Length);
        await RequireManagedReferencesAsync(true, cancellationToken);
        var removed = await _client.DeleteReferencesAsync(new DeleteReferencesRequest { ReferencesToDelete = removals }, cancellationToken);
        Good(removed.ResponseHeader.ServiceResult);
        RequireStatuses(removed.Results, removals.Length);
        await RequireManagedReferencesAsync(false, cancellationToken);
        var deleted = await _client.DeleteNodesAsync(new DeleteNodesRequest { NodesToDelete = deletes }, cancellationToken);
        Good(deleted.ResponseHeader.ServiceResult);
        RequireStatuses(deleted.Results, deletes.Length);
        var missing = await _client.ReadAsync(new ReadRequest { NodesToRead = reads, TimestampsToReturn = TimestampsToReturn.Neither }, cancellationToken);
        Good(missing.ResponseHeader.ServiceResult);
        if (missing.Results?.Length != _batchSize) throw new InvalidOperationException("Deleted-node read returned an incomplete batch.");
        foreach (var item in missing.Results)
            if (item.StatusCode != UaStatusCodes.BadNodeIdUnknown) throw new InvalidOperationException("DeleteNodes retained a created node.");
    }

    /// <summary>实际浏览动态节点的反向引用，完整校验创建和删除后的关系及目标元数据。</summary>
    private async ValueTask RequireManagedReferencesAsync(bool expected, CancellationToken cancellationToken)
    {
        var descriptions = new BrowseDescription[_batchSize];
        for (var index = 0; index < descriptions.Length; index++)
            descriptions[index] = new BrowseDescription
            {
                NodeId = _managedNodes[index],
                ReferenceTypeId = UaNodeIds.Organizes,
                BrowseDirection = BrowseDirection.Inverse,
                ResultMask = UaBrowseResultMasks.All
            };
        var response = await _client.BrowseAsync(new BrowseRequest { NodesToBrowse = descriptions }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        if (response.Results?.Length != descriptions.Length) throw new InvalidOperationException("Managed browse returned an incomplete batch.");
        foreach (var result in response.Results)
        {
            Good(result.StatusCode);
            if (result.ContinuationPoint is { Length: > 0 } || (result.References?.Length ?? 0) != (expected ? 1 : 0))
                throw new InvalidOperationException("Managed reference mutation did not preserve the expected graph.");
            if (expected)
            {
                var reference = result.References![0];
                if (reference.NodeId != new UaExpandedNodeId(_values) || reference.IsForward || reference.ReferenceTypeId != UaNodeIds.Organizes
                    || reference.NodeClass != NodeClass.Object || reference.BrowseName != new UaQualifiedName(_values.NamespaceIndex, TransportContract.ValuesName)
                    || reference.DisplayName.Text != TransportContract.ValuesName || !string.IsNullOrEmpty(reference.DisplayName.Locale)
                    || reference.TypeDefinition != new UaExpandedNodeId(UaNodeIds.FolderType))
                    throw new InvalidOperationException("Managed reference mutation changed the target or reference metadata.");
            }
        }
    }

    /// <summary>完整消费一千条引用，检查唯一身份、方向、名称、节点类及类型定义，不以计数代替正文。</summary>
    private async ValueTask BrowseAsync(CancellationToken cancellationToken)
    {
        var response = await _client.BrowseAsync(new BrowseRequest
        {
            RequestedMaxReferencesPerNode = _workload == "BrowsePaged" ? TransportContract.BrowsePageSize : TransportContract.VariableCount,
            NodesToBrowse = new[] { new BrowseDescription { NodeId = _values, BrowseDirection = BrowseDirection.Forward,
                ReferenceTypeId = UaNodeIds.Organizes, IncludeSubtypes = false, NodeClassMask = (uint)NodeClass.Variable,
                ResultMask = UaBrowseResultMasks.All } }
        }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        if (response.Results is not { Length: 1 }) throw new InvalidOperationException("Browse returned an incomplete result.");
        var seen = new bool[TransportContract.VariableCount];
        var result = response.Results[0];
        var count = 0;
        var pages = 0;
        while (true)
        {
            Good(result.StatusCode);
            if (result.References is not { Length: > 0 } || ++pages > TransportContract.VariableCount
                || _workload == "BrowsePaged" && result.References.Length > TransportContract.BrowsePageSize)
                throw new InvalidOperationException("Browse returned an empty or oversized page.");
            foreach (var reference in result.References)
            {
                var name = reference.NodeId.NodeId.StringIdentifier;
                if (name == null || !name.StartsWith("Value.", StringComparison.Ordinal)
                    || !int.TryParse(name.AsSpan("Value.".Length), NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                    || (uint)index >= TransportContract.VariableCount || seen[index]
                    || reference.NodeId != new UaExpandedNodeId(_nodes[index]) || name != _names[index]
                    || reference.ReferenceTypeId != UaNodeIds.Organizes || !reference.IsForward || reference.NodeClass != NodeClass.Variable
                    || reference.BrowseName != new UaQualifiedName(_values.NamespaceIndex, _names[index])
                    || reference.DisplayName.Text != _names[index] || !string.IsNullOrEmpty(reference.DisplayName.Locale)
                    || reference.TypeDefinition != new UaExpandedNodeId(UaNodeIds.BaseDataVariableType))
                    throw new InvalidOperationException("Browse returned an incorrect or duplicated reference.");
                seen[index] = true;
                count++;
            }
            if (result.ContinuationPoint is not { Length: > 0 }) break;
            if (_workload != "BrowsePaged" || count >= TransportContract.VariableCount)
                throw new InvalidOperationException("Browse retained an unexpected continuation point.");
            var next = await _client.BrowseNextAsync(new BrowseNextRequest
            {
                ContinuationPoints = new[] { result.ContinuationPoint }
            }, cancellationToken);
            Good(next.ResponseHeader.ServiceResult);
            if (next.Results is not { Length: 1 }) throw new InvalidOperationException("BrowseNext returned an incomplete result.");
            result = next.Results[0];
        }
        if (count != TransportContract.VariableCount)
            throw new InvalidOperationException("Browse did not return the entire declared graph.");
    }

    /// <summary>批量路径翻译验证每项最终目标与完整路径消费，不能只比较成功状态。</summary>
    private async ValueTask TranslateAsync(CancellationToken cancellationToken)
    {
        var paths = new BrowsePath[_batchSize];
        for (var index = 0; index < paths.Length; index++)
            paths[index] = new BrowsePath
            {
                StartingNode = _values,
                RelativePath = new RelativePath
                {
                    Elements = new[] { new RelativePathElement
                {
                    ReferenceTypeId = UaNodeIds.Organizes, TargetName = new UaQualifiedName(_values.NamespaceIndex, _names[index])
                } }
                }
            };
        var response = await _client.TranslateBrowsePathsToNodeIdsAsync(new TranslateBrowsePathsToNodeIdsRequest { BrowsePaths = paths }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        if (response.Results?.Length != _batchSize) throw new InvalidOperationException("Translate returned an incomplete batch.");
        for (var index = 0; index < response.Results.Length; index++)
        {
            var result = response.Results[index];
            Good(result.StatusCode);
            if (result.Targets is not { Length: 1 } || result.Targets[0].TargetId != new UaExpandedNodeId(_nodes[index])
                || result.Targets[0].RemainingPathIndex != uint.MaxValue)
                throw new InvalidOperationException("Translate did not preserve the complete target path.");
        }
    }

    /// <summary>提交标准查询或发现服务请求，核对应用服务器的拒绝状态，再在原会话完整读取标量。</summary>
    private async ValueTask VerifyServiceRefusalAsync(CancellationToken cancellationToken)
    {
        uint status;
        try
        {
            if (_workload == "QueryFirst")
            {
                var response = await _client.QueryFirstAsync(new QueryFirstRequest
                {
                    MaxDataSetsToReturn = 1,
                    MaxReferencesToReturn = 1,
                    NodeTypes = new[] { new NodeTypeDescription
                    {
                        TypeDefinitionNode = new UaExpandedNodeId(UaNodeIds.BaseObjectType), IncludeSubTypes = true,
                        DataToReturn = new[] { new QueryDataDescription { AttributeId = UaAttributeIds.NodeId, RelativePath = new RelativePath() } }
                    } }
                }, cancellationToken);
                status = response.ResponseHeader.ServiceResult;
            }
            else if (TransportContract.IsQueryWorkload(_workload))
            {
                var response = await _client.QueryNextAsync(new QueryNextRequest
                {
                    ReleaseContinuationPoint = _workload == "QueryNextRelease",
                    ContinuationPoint = "unknown-query-cursor"u8.ToArray()
                }, cancellationToken);
                status = response.ResponseHeader.ServiceResult;
            }
            else if (_workload == "FindServersOnNetworkRefused")
            {
                var response = await _client.FindServersOnNetworkAsync(new FindServersOnNetworkRequest
                { StartingRecordId = 0, MaxRecordsToReturn = 1, ServerCapabilityFilter = ["DA"] }, cancellationToken);
                status = response.ResponseHeader.ServiceResult;
            }
            else
            {
                var server = new RegisteredServer
                {
                    ServerUri = TransportContract.ServerUri,
                    ProductUri = TransportContract.ModelUri,
                    ServerNames = [new UaLocalizedText("Benchmark server")],
                    ServerType = ApplicationType.Server,
                    DiscoveryUrls = ["opc.tcp://localhost:4840/registered"],
                    IsOnline = true
                };
                status = _workload == "RegisterServerRefused"
                    ? (await _client.RegisterServerAsync(new RegisterServerRequest { Server = server }, cancellationToken)).ResponseHeader.ServiceResult
                    : (await _client.RegisterServer2Async(new RegisterServer2Request
                    { Server = server, DiscoveryConfiguration = [] }, cancellationToken)).ResponseHeader.ServiceResult;
            }
        }
        catch (UaException error) when (error.IsServiceResponse)
        {
            status = error.StatusCode;
        }
        if (status != UaStatusCodes.BadServiceUnsupported)
            throw new InvalidOperationException($"Expected BadServiceUnsupported from {_workload}, received {status:X8}.");
        await ReadValuesAsync(0, 0, cancellationToken);
    }

    /// <summary>注册、通过返回的身份实际读值并注销组成一次操作，避免只测没有消费的别名响应。</summary>
    private async ValueTask RegisterReadAsync(CancellationToken cancellationToken)
    {
        var registered = await _client.RegisterNodesAsync(new RegisterNodesRequest
        {
            NodesToRegister = _nodes.AsSpan(0, _batchSize).ToArray()
        }, cancellationToken);
        Good(registered.ResponseHeader.ServiceResult);
        if (registered.RegisteredNodeIds?.Length != _batchSize) throw new InvalidOperationException("RegisterNodes returned an incomplete batch.");
        try
        {
            var reads = new ReadValueId[_batchSize];
            for (var index = 0; index < reads.Length; index++)
                reads[index] = new ReadValueId { NodeId = registered.RegisteredNodeIds[index], AttributeId = UaAttributeIds.Value };
            var response = await _client.ReadAsync(new ReadRequest { NodesToRead = reads, TimestampsToReturn = TimestampsToReturn.Neither }, cancellationToken);
            Good(response.ResponseHeader.ServiceResult);
            if (response.Results?.Length != _batchSize) throw new InvalidOperationException("Registered read returned an incomplete batch.");
            for (var index = 0; index < response.Results.Length; index++)
            {
                var value = response.Results[index];
                Good(value.StatusCode);
                if (value.Value is not { Type: UaBuiltInType.Double, IsArray: false } variant
                    || variant.GetDouble() != VariableValue(0, index) || value.SourceTimestamp != null || value.ServerTimestamp != null)
                    throw new InvalidOperationException("Registered read returned an incorrect value.");
            }
        }
        finally
        {
            var response = await _client.UnregisterNodesAsync(new UnregisterNodesRequest
            {
                NodesToUnregister = registered.RegisteredNodeIds
            }, cancellationToken);
            Good(response.ResponseHeader.ServiceResult);
        }
    }

    /// <summary>变化的Int32输入及跨Int32上限的Int64输出均进入实际线协议，不重复测恒定响应。</summary>
    private async ValueTask CallAsync(int iteration, CancellationToken cancellationToken)
    {
        var response = await _client.CallAsync(new CallRequest
        {
            MethodsToCall = new[] { new CallMethodRequest
        {
            ObjectId = _calculator, MethodId = _add,
            InputArguments = new[] { UaVariant.FromInt32(int.MaxValue), UaVariant.FromInt32(iteration) }
        } }
        }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        if (response.Results is not { Length: 1 }) throw new InvalidOperationException("Call returned an incomplete result.");
        var result = response.Results[0];
        Good(result.StatusCode);
        if (result.InputArgumentResults is { Length: > 0 })
            foreach (var status in result.InputArgumentResults) Good(status);
        if (result.OutputArguments is not { Length: 1 } || result.OutputArguments[0].Type != UaBuiltInType.Int64
            || result.OutputArguments[0].IsArray || result.OutputArguments[0].GetInt64() != (long)int.MaxValue + iteration)
            throw new InvalidOperationException("Call did not preserve the complete Int64 result.");
    }

    /// <summary>精确要求Good，Uncertain或其它Good子状态不得掩盖本负载的语义变化。</summary>
    private static void Good(uint status)
    {
        if (status != UaStatusCodes.Good) throw new UaException(status, $"A transport benchmark operation did not return Good: 0x{status:X8}.");
    }

    /// <summary>完整释放真实会话及通道；关闭后的快照由宿主在释放完成后读取。</summary>
    public async ValueTask DisposeAsync()
    {
        try { if (_faultControl != null) await _faultControl.DisposeAsync(); }
        finally
        {
            try
            {
                try { _modelLoader?.Dispose(); }
                finally { await _client.DisposeAsync(); }
            }
            finally
            {
                try { if (_recoveryWriter != null) await _recoveryWriter.DisposeAsync(); }
                finally
                {
                    try { if (_reverseListener != null) await _reverseListener.DisposeAsync(); }
                    finally
                    {
                        try { _tlsTrusted?.Dispose(); }
                        finally { _security?.Dispose(); }
                    }
                }
            }
        }
    }
}
