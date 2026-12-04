using System;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

using Opc.Ua;

namespace TGateway.OpcUa.TransportBenchmarks;

/// <summary>官方客户端直接发送原生服务对象，完整响应由官方解码器消费并独立校验。</summary>
internal sealed class ReferenceClient : ITransportBenchmarkClient
{
    /// <summary>每个宿主固定一个业务负载，不在采样过程中重新选型。</summary>
    private readonly string _workload;

    /// <summary>每次读写服务包含的变量数量，变量图本身始终保持一千项。</summary>
    private readonly int _batchSize;

    /// <summary>DiscoveryClient拥有真实官方传输通道，释放时关闭通道而不借用另一实现。</summary>
    private DiscoveryClient? _discovery;

    /// <summary>Session身份只属于本进程和当前物理连接。</summary>
    private NodeId _token;

    /// <summary>原生请求头使用单调递增句柄，避免测量中发生响应身份冲突。</summary>
    private uint _handle;

    /// <summary>节点身份在真实命名空间发现后构造，热路径不重复解析字符串。</summary>
    private NodeId[] _nodes = Array.Empty<NodeId>();

    /// <summary>预先保存相同业务名称，正文校验不依赖格式化的额外分配。</summary>
    private string[] _names = Array.Empty<string>();

    /// <summary>完整浏览的唯一业务对象，不包含标准图或方法引用。</summary>
    private NodeId _values;

    /// <summary>方法归属使用实际服务器命名空间索引。</summary>
    private NodeId _calculator;

    /// <summary>方法与对象身份分别编码和验证。</summary>
    private NodeId _add;

    /// <summary>双方使用同一业务参数，所有请求与响应由各自公开协议类型表示。</summary>
    internal ReferenceClient(string workload, int batchSize)
    {
        _workload = workload;
        _batchSize = batchSize;
    }

    /// <summary>计量外完成端点发现、匿名激活及NamespaceArray读取，拒绝模型身份缺失或重复。</summary>
    public async ValueTask ConnectAsync(string endpoint, CancellationToken cancellationToken)
    {
        var configuration = EndpointConfiguration.Create();
        configuration.MaxMessageSize = TransportContract.MaximumMessageBytes;
        configuration.MaxBufferSize = TransportContract.MaximumChunkBytes;
        configuration.MaxStringLength = TransportContract.MaximumFieldBytes;
        configuration.MaxByteStringLength = TransportContract.MaximumFieldBytes;
        configuration.MaxArrayLength = TransportContract.MaximumArrayLength;
        configuration.MaxEncodingNestingLevels = TransportContract.MaximumNestingLevels;
        _discovery = await DiscoveryClient.CreateAsync(new Uri(endpoint), configuration, new ReferenceTelemetry(), ct: cancellationToken);
        var endpoints = await _discovery.GetEndpointsAsync(default, cancellationToken);
        var selected = endpoints.Memory.ToArray().Single(item => item.SecurityMode == MessageSecurityMode.None && item.SecurityPolicyUri == SecurityPolicies.None);
        var policy = selected.UserIdentityTokens.Memory.ToArray().Single(item => item.TokenType == UserTokenType.Anonymous);
        var channel = _discovery.TransportChannel;
        var created = (CreateSessionResponse)await channel.SendRequestAsync(new CreateSessionRequest
        {
            RequestHeader = Header(), EndpointUrl = endpoint, SessionName = TransportContract.ClientUri,
            ClientDescription = new ApplicationDescription { ApplicationUri = TransportContract.ClientUri, ProductUri = TransportContract.ModelUri,
                ApplicationName = new LocalizedText(TransportContract.ClientUri), ApplicationType = ApplicationType.Client },
            ClientNonce = ByteString.Create(RandomNumberGenerator.GetBytes(32)), RequestedSessionTimeout = 60000,
            MaxResponseMessageSize = TransportContract.MaximumMessageBytes
        }, cancellationToken);
        Good(created.ResponseHeader.ServiceResult);
        _token = created.AuthenticationToken;
        var activated = await channel.SendRequestAsync(new ActivateSessionRequest
        {
            RequestHeader = Header(), UserIdentityToken = new ExtensionObject(new AnonymousIdentityToken { PolicyId = policy.PolicyId })
        }, cancellationToken);
        Good(activated.ResponseHeader.ServiceResult);
        var response = (ReadResponse)await channel.SendRequestAsync(new ReadRequest
        {
            RequestHeader = Header(), TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { new ReadValueId { NodeId = VariableIds.Server_NamespaceArray, AttributeId = Attributes.Value } }
        }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        if (response.Results.Count != 1) throw new InvalidOperationException("The namespace response is incomplete.");
        var value = response.Results[0];
        Good(value.StatusCode);
        if (value.WrappedValue.TypeInfo.BuiltInType != BuiltInType.String || value.WrappedValue.TypeInfo.ValueRank != ValueRanks.OneDimension)
            throw new InvalidOperationException("The namespace response has the wrong type.");
        var uris = value.WrappedValue.GetStringArray().Memory.ToArray();
        var index = Array.IndexOf(uris, TransportContract.ModelUri);
        if (index <= 0 || index > ushort.MaxValue || Array.LastIndexOf(uris, TransportContract.ModelUri) != index)
            throw new InvalidOperationException("The model namespace is missing or ambiguous.");
        var ns = checked((ushort)index);
        _nodes = new NodeId[TransportContract.VariableCount];
        _names = new string[_nodes.Length];
        for (var position = 0; position < _nodes.Length; position++)
        {
            _names[position] = TransportContract.VariableName(position);
            _nodes[position] = new NodeId(_names[position], ns);
        }
        _values = new NodeId(TransportContract.ValuesName, ns);
        _calculator = new NodeId(TransportContract.CalculatorName, ns);
        _add = new NodeId(TransportContract.AddName, ns);
    }

    /// <summary>构造和提交完整原生请求，并逐项检查状态、类型、数值和约定时标。</summary>
    public async ValueTask InvokeAsync(int iteration, CancellationToken cancellationToken)
    {
        if (_workload is "Browse" or "BrowsePaged")
            await BrowseAsync(cancellationToken);
        else if (_workload == "Translate")
            await TranslateAsync(cancellationToken);
        else if (_workload == "RegisterRead")
            await RegisterReadAsync(cancellationToken);
        else if (_workload == "Call")
            await CallAsync(iteration, cancellationToken);
        else
        {
            var channel = _discovery!.TransportChannel;
            if (_workload == "WriteRead")
            {
                var writes = new WriteValue[_batchSize];
                for (var index = 0; index < writes.Length; index++)
                    writes[index] = new WriteValue { NodeId = _nodes[index], AttributeId = Attributes.Value,
                        Value = new DataValue(Variant.From(TransportContract.Value(iteration, index))) };
                var response = (WriteResponse)await channel.SendRequestAsync(new WriteRequest { RequestHeader = Header(), NodesToWrite = writes }, cancellationToken);
                Good(response.ResponseHeader.ServiceResult);
                if (response.Results.Count != _batchSize) throw new InvalidOperationException("Write returned an incomplete batch.");
                foreach (var status in response.Results) Good(status);
            }
            var reads = new ReadValueId[_batchSize];
            for (var index = 0; index < reads.Length; index++)
                reads[index] = new ReadValueId { NodeId = _nodes[index], AttributeId = Attributes.Value };
            var result = (ReadResponse)await channel.SendRequestAsync(new ReadRequest
            {
                RequestHeader = Header(), TimestampsToReturn = TimestampsToReturn.Neither, NodesToRead = reads
            }, cancellationToken);
            Good(result.ResponseHeader.ServiceResult);
            if (result.Results.Count != _batchSize) throw new InvalidOperationException("Read returned an incomplete batch.");
            for (var index = 0; index < result.Results.Count; index++)
            {
                var value = result.Results[index];
                Good(value.StatusCode);
                if (value.WrappedValue.TypeInfo.BuiltInType != BuiltInType.Double || value.WrappedValue.TypeInfo.ValueRank != ValueRanks.Scalar
                    || value.WrappedValue.GetDouble() != TransportContract.Value(_workload == "WriteRead" ? iteration : 0, index)
                    || value.SourceTimestamp != default || value.ServerTimestamp != default)
                    throw new InvalidOperationException("Read did not preserve the complete expected scalar and timestamp contract.");
            }
        }
    }

    /// <summary>原生浏览返回全部一千条引用，校验唯一身份、全部投影字段和完整终页。</summary>
    private async ValueTask BrowseAsync(CancellationToken cancellationToken)
    {
        var response = (BrowseResponse)await _discovery!.TransportChannel.SendRequestAsync(new BrowseRequest
        {
            RequestHeader = Header(), RequestedMaxReferencesPerNode = _workload == "BrowsePaged"
                ? TransportContract.BrowsePageSize : TransportContract.VariableCount,
            NodesToBrowse = new[] { new BrowseDescription { NodeId = _values, BrowseDirection = BrowseDirection.Forward,
                ReferenceTypeId = ReferenceTypeIds.Organizes, IncludeSubtypes = false, NodeClassMask = (uint)NodeClass.Variable,
                ResultMask = (uint)BrowseResultMask.All } }
        }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        if (response.Results.Count != 1) throw new InvalidOperationException("Browse returned an incomplete result.");
        var result = response.Results[0];
        var seen = new bool[TransportContract.VariableCount];
        var count = 0;
        var pages = 0;
        while (true)
        {
            Good(result.StatusCode);
            if (result.References.Count == 0 || ++pages > TransportContract.VariableCount
                || _workload == "BrowsePaged" && result.References.Count > TransportContract.BrowsePageSize)
                throw new InvalidOperationException("Browse returned an empty or oversized page.");
            foreach (var reference in result.References)
            {
                if (!reference.NodeId.TryGetValue(out string name) || !name.StartsWith("Value.", StringComparison.Ordinal)
                    || !int.TryParse(name.AsSpan("Value.".Length), NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                    || (uint)index >= TransportContract.VariableCount || seen[index]
                    || reference.NodeId != new ExpandedNodeId(_nodes[index]) || name != _names[index]
                    || reference.ReferenceTypeId != ReferenceTypeIds.Organizes || !reference.IsForward || reference.NodeClass != NodeClass.Variable
                    || reference.BrowseName != new QualifiedName(_names[index], _values.NamespaceIndex)
                    || reference.DisplayName.Text != _names[index] || !string.IsNullOrEmpty(reference.DisplayName.Locale)
                    || reference.TypeDefinition != new ExpandedNodeId(VariableTypeIds.BaseDataVariableType))
                    throw new InvalidOperationException("Browse returned an incorrect or duplicated reference.");
                seen[index] = true;
                count++;
            }
            if (result.ContinuationPoint.IsEmpty) break;
            if (_workload != "BrowsePaged" || count >= TransportContract.VariableCount)
                throw new InvalidOperationException("Browse retained an unexpected continuation point.");
            var next = (BrowseNextResponse)await _discovery.TransportChannel.SendRequestAsync(new BrowseNextRequest
            {
                RequestHeader = Header(), ContinuationPoints = new[] { result.ContinuationPoint }
            }, cancellationToken);
            Good(next.ResponseHeader.ServiceResult);
            if (next.Results.Count != 1) throw new InvalidOperationException("BrowseNext returned an incomplete result.");
            result = next.Results[0];
        }
        if (count != TransportContract.VariableCount)
            throw new InvalidOperationException("Browse did not return the entire declared graph.");
    }

    /// <summary>官方原生路径翻译采用相同批量和起点，核对每项最终节点及完整路径消费。</summary>
    private async ValueTask TranslateAsync(CancellationToken cancellationToken)
    {
        var paths = new BrowsePath[_batchSize];
        for (var index = 0; index < paths.Length; index++)
            paths[index] = new BrowsePath
            {
                StartingNode = _values,
                RelativePath = new RelativePath { Elements = new[] { new RelativePathElement
                {
                    ReferenceTypeId = ReferenceTypeIds.Organizes, TargetName = new QualifiedName(_names[index], _values.NamespaceIndex)
                } } }
            };
        var response = (TranslateBrowsePathsToNodeIdsResponse)await _discovery!.TransportChannel.SendRequestAsync(
            new TranslateBrowsePathsToNodeIdsRequest { RequestHeader = Header(), BrowsePaths = paths }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        if (response.Results.Count != _batchSize) throw new InvalidOperationException("Translate returned an incomplete batch.");
        for (var index = 0; index < response.Results.Count; index++)
        {
            var result = response.Results[index];
            Good(result.StatusCode);
            if (result.Targets.Count != 1 || result.Targets[0].TargetId != new ExpandedNodeId(_nodes[index])
                || result.Targets[0].RemainingPathIndex != uint.MaxValue)
                throw new InvalidOperationException("Translate did not preserve the complete target path.");
        }
    }

    /// <summary>按返回的注册身份完成真实读取并注销，包含三个服务和全部结果消费。</summary>
    private async ValueTask RegisterReadAsync(CancellationToken cancellationToken)
    {
        var channel = _discovery!.TransportChannel;
        var registered = (RegisterNodesResponse)await channel.SendRequestAsync(new RegisterNodesRequest
        {
            RequestHeader = Header(), NodesToRegister = _nodes.AsSpan(0, _batchSize).ToArray()
        }, cancellationToken);
        Good(registered.ResponseHeader.ServiceResult);
        if (registered.RegisteredNodeIds.Count != _batchSize) throw new InvalidOperationException("RegisterNodes returned an incomplete batch.");
        try
        {
            var reads = new ReadValueId[_batchSize];
            for (var index = 0; index < reads.Length; index++)
                reads[index] = new ReadValueId { NodeId = registered.RegisteredNodeIds[index], AttributeId = Attributes.Value };
            var response = (ReadResponse)await channel.SendRequestAsync(new ReadRequest
            {
                RequestHeader = Header(), NodesToRead = reads, TimestampsToReturn = TimestampsToReturn.Neither
            }, cancellationToken);
            Good(response.ResponseHeader.ServiceResult);
            if (response.Results.Count != _batchSize) throw new InvalidOperationException("Registered read returned an incomplete batch.");
            for (var index = 0; index < response.Results.Count; index++)
            {
                var value = response.Results[index];
                Good(value.StatusCode);
                if (value.WrappedValue.TypeInfo.BuiltInType != BuiltInType.Double || value.WrappedValue.TypeInfo.ValueRank != ValueRanks.Scalar
                    || value.WrappedValue.GetDouble() != TransportContract.Value(0, index) || value.SourceTimestamp != default || value.ServerTimestamp != default)
                    throw new InvalidOperationException("Registered read returned an incorrect value.");
            }
        }
        finally
        {
            var response = await channel.SendRequestAsync(new UnregisterNodesRequest
            {
                RequestHeader = Header(), NodesToUnregister = registered.RegisteredNodeIds
            }, cancellationToken);
            Good(response.ResponseHeader.ServiceResult);
        }
    }

    /// <summary>变化输入通过真实Int32方法参数发送，输出必须是独立Int64标量并保持准确和值。</summary>
    private async ValueTask CallAsync(int iteration, CancellationToken cancellationToken)
    {
        var response = (CallResponse)await _discovery!.TransportChannel.SendRequestAsync(new CallRequest
        {
            RequestHeader = Header(), MethodsToCall = new[] { new CallMethodRequest { ObjectId = _calculator, MethodId = _add,
                InputArguments = new[] { Variant.From(int.MaxValue), Variant.From(iteration) } } }
        }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        if (response.Results.Count != 1) throw new InvalidOperationException("Call returned an incomplete result.");
        var result = response.Results[0];
        Good(result.StatusCode);
        foreach (var status in result.InputArgumentResults) Good(status);
        if (result.OutputArguments.Count != 1 || result.OutputArguments[0].TypeInfo.BuiltInType != BuiltInType.Int64
            || result.OutputArguments[0].TypeInfo.ValueRank != ValueRanks.Scalar || result.OutputArguments[0].GetInt64() != (long)int.MaxValue + iteration)
            throw new InvalidOperationException("Call did not preserve the complete Int64 result.");
    }

    /// <summary>请求认证、UTC时标和单调句柄进入真实官方编码路径，超时提示与新客户端一致。</summary>
    private RequestHeader Header() => new() { AuthenticationToken = _token, Timestamp = DateTimeUtc.Now, RequestHandle = ++_handle, TimeoutHint = 10000 };

    /// <summary>仅接受精确Good，不把其它品质或子状态当作本合同的成功响应。</summary>
    private static void Good(StatusCode status)
    {
        if (status != StatusCodes.Good) throw new ServiceResultException(status, "A transport benchmark operation did not return Good.");
    }

    /// <summary>先真实关闭会话再释放官方通道，任何关闭失败均保留到进程退出。</summary>
    public async ValueTask DisposeAsync()
    {
        if (_discovery == null) return;
        try
        {
            if (!_token.IsNull)
            {
                using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                var response = await _discovery.TransportChannel.SendRequestAsync(new CloseSessionRequest
                {
                    RequestHeader = Header(), DeleteSubscriptions = true
                }, shutdown.Token);
                Good(response.ResponseHeader.ServiceResult);
            }
        }
        finally
        {
            _discovery.Dispose();
            _discovery = null;
        }
    }
}
