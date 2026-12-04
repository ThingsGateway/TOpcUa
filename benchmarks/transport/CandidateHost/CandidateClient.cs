using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.TransportBenchmarks;

/// <summary>使用新驱动公开会话和服务，计量包含请求构造以及完整响应消费。</summary>
internal sealed class CandidateClient : ITransportBenchmarkClient
{
    /// <summary>一个宿主独占一条连接及一个匿名会话，退出时释放全部在途请求。</summary>
    private readonly UaClient _client = new() { ApplicationUri = TransportContract.ClientUri };

    /// <summary>负载身份在启动时固定，采样中不改变语义。</summary>
    private readonly string _workload;

    /// <summary>批量只影响一次服务的节点数量，服务端图始终保持完整规模。</summary>
    private readonly int _batchSize;

    /// <summary>协议节点身份在命名空间发现后建立，热路径不重复解析文本身份。</summary>
    private UaNodeId[] _nodes = Array.Empty<UaNodeId>();

    /// <summary>期望名称作为业务输入预先保存，双方校验不引入不同的格式化负载。</summary>
    private string[] _names = Array.Empty<string>();

    /// <summary>浏览对象使用服务器实际分配的命名空间。</summary>
    private UaNodeId _values;

    /// <summary>求和对象在连接后绑定实际命名空间。</summary>
    private UaNodeId _calculator;

    /// <summary>方法身份与所属对象分别校验和提交。</summary>
    private UaNodeId _add;

    /// <summary>固定业务负载，连接与预热由共享计量器在测量外安排。</summary>
    internal CandidateClient(string workload, int batchSize)
    {
        _workload = workload;
        _batchSize = batchSize;
    }

    /// <summary>通过真实NamespaceArray定位模型，拒绝缺失、重复URI及错误类型。</summary>
    public async ValueTask ConnectAsync(string endpoint, CancellationToken cancellationToken)
    {
        await _client.ConnectAsync(endpoint, cancellationToken);
        await _client.OpenSessionAsync(cancellationToken);
        var response = await _client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { new ReadValueId { NodeId = UaNodeIds.NamespaceArray, AttributeId = UaAttributeIds.Value } }
        }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        if (response.Results is not { Length: 1 } || response.Results[0].Value is not { Type: UaBuiltInType.String, IsArray: true, Value: string[] uris })
            throw new InvalidOperationException("The namespace response is incomplete.");
        Good(response.Results[0].StatusCode);
        var index = Array.IndexOf(uris, TransportContract.ModelUri);
        if (index <= 0 || index > ushort.MaxValue || Array.LastIndexOf(uris, TransportContract.ModelUri) != index)
            throw new InvalidOperationException("The model namespace is missing or ambiguous.");
        var ns = checked((ushort)index);
        _nodes = new UaNodeId[TransportContract.VariableCount];
        _names = new string[_nodes.Length];
        for (var position = 0; position < _nodes.Length; position++)
        {
            _names[position] = TransportContract.VariableName(position);
            _nodes[position] = new UaNodeId(_names[position], ns);
        }
        _values = new UaNodeId(TransportContract.ValuesName, ns);
        _calculator = new UaNodeId(TransportContract.CalculatorName, ns);
        _add = new UaNodeId(TransportContract.AddName, ns);
    }

    /// <summary>写后读为两次真实服务；其它负载每样本包含一个完整服务及所有结果校验。</summary>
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
            if (_workload == "WriteRead")
            {
                var writes = new WriteValue[_batchSize];
                for (var index = 0; index < writes.Length; index++)
                    writes[index] = new WriteValue { NodeId = _nodes[index], AttributeId = UaAttributeIds.Value,
                        Value = new UaDataValue(UaVariant.FromDouble(TransportContract.Value(iteration, index))) };
                var response = await _client.WriteAsync(new WriteRequest { NodesToWrite = writes }, cancellationToken);
                Good(response.ResponseHeader.ServiceResult);
                if (response.Results?.Length != _batchSize) throw new InvalidOperationException("Write returned an incomplete batch.");
                foreach (var status in response.Results) Good(status);
            }
            var reads = new ReadValueId[_batchSize];
            for (var index = 0; index < reads.Length; index++)
                reads[index] = new ReadValueId { NodeId = _nodes[index], AttributeId = UaAttributeIds.Value };
            var result = await _client.ReadAsync(new ReadRequest { TimestampsToReturn = TimestampsToReturn.Neither, NodesToRead = reads }, cancellationToken);
            Good(result.ResponseHeader.ServiceResult);
            if (result.Results?.Length != _batchSize) throw new InvalidOperationException("Read returned an incomplete batch.");
            for (var index = 0; index < result.Results.Length; index++)
            {
                var value = result.Results[index];
                Good(value.StatusCode);
                if (value.Value is not { Type: UaBuiltInType.Double, IsArray: false } variant
                    || variant.GetDouble() != TransportContract.Value(_workload == "WriteRead" ? iteration : 0, index)
                    || value.SourceTimestamp != null || value.ServerTimestamp != null)
                    throw new InvalidOperationException("Read did not preserve the complete expected scalar and timestamp contract.");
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
                RelativePath = new RelativePath { Elements = new[] { new RelativePathElement
                {
                    ReferenceTypeId = UaNodeIds.Organizes, TargetName = new UaQualifiedName(_values.NamespaceIndex, _names[index])
                } } }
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
                    || variant.GetDouble() != TransportContract.Value(0, index) || value.SourceTimestamp != null || value.ServerTimestamp != null)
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
        var response = await _client.CallAsync(new CallRequest { MethodsToCall = new[] { new CallMethodRequest
        {
            ObjectId = _calculator, MethodId = _add,
            InputArguments = new[] { UaVariant.FromInt32(int.MaxValue), UaVariant.FromInt32(iteration) }
        } } }, cancellationToken);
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
        if (status != UaStatusCodes.Good) throw new UaException(status, "A transport benchmark operation did not return Good.");
    }

    /// <summary>完整释放真实会话及通道；关闭后的快照由宿主在释放完成后读取。</summary>
    public ValueTask DisposeAsync() => _client.DisposeAsync();
}
