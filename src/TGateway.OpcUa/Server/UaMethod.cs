using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 固定方法参数合同与业务委托；签名在构造时复制，调用不使用反射或运行时类型生成。
/// </summary>
public sealed class UaMethod
{
    /// <summary>
    /// Call 服务正文及单个方法请求或结果各占一层，参数与诊断必须预留完整线上包络。
    /// </summary>
    private const int CallEnvelopeDepth = 2;

    /// <summary>
    /// 按协议顺序保存的独占输入参数定义。
    /// </summary>
    private readonly Argument[] _inputs;

    /// <summary>
    /// 按协议顺序保存的独占输出参数定义。
    /// </summary>
    private readonly Argument[] _outputs;

    /// <summary>
    /// 声明的可选尾参数个数，对应可浏览的可选参数描述引用。
    /// </summary>
    internal int OptionalInputCount { get; }

    /// <summary>
    /// 当前签名需要发布的输入属性元素数。
    /// </summary>
    internal int InputCount => _inputs.Length;

    /// <summary>
    /// 当前签名需要发布的输出属性元素数。
    /// </summary>
    internal int OutputCount => _outputs.Length;

    /// <summary>成功终结会删除自身模型的内部方法；完成复核仅豁免已删除状态，仍完整验证会话、角色及安全限制。</summary>
    internal bool RemovesOwnNode { get; set; }

    /// <summary>标准对象可观察已完成验证的调用结果；没有观察器的普通方法保持原有快路径。</summary>
    internal Action<UaMethodContext, CallMethodResult>? Completed { get; set; }

    /// <summary>
    /// 独立宿主绑定的业务处理器，输出存储在响应编码完成前不得修改或归还。
    /// </summary>
    private readonly UaMethodHandler _handler;

    /// <summary>
    /// 业务可执行开关，读写使用跨线程可见的整数状态。
    /// </summary>
    private int _executable = 1;

    /// <summary>
    /// 当前匿名身份的执行许可，不替代后续的节点角色授权。
    /// </summary>
    private int _userExecutable = 1;

    /// <summary>
    /// 安装固定签名；可选参数只能位于输入尾部，省略时向业务传入空 Variant。
    /// </summary>
    public UaMethod(Argument[]? inputArguments, Argument[]? outputArguments, UaMethodHandler handler,
        int optionalInputCount = 0)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _inputs = SnapshotArguments(inputArguments);
        _outputs = SnapshotArguments(outputArguments);
        if ((uint)optionalInputCount > (uint)_inputs.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(optionalInputCount));
        }

        OptionalInputCount = optionalInputCount;
        _handler = handler;
    }

    /// <summary>实例绑定复制已验证的参数合同，类型声明的处理器与Executable不被业务状态机改写。</summary>
    internal UaMethod Bind(UaMethodHandler handler) => new(_inputs, _outputs, handler, OptionalInputCount);

    /// <summary>标准诊断保存参数合同的独占副本，不能把方法内部可变Argument数组交给外部。</summary>
    internal Argument[] CopyArguments(bool input) => SnapshotArguments(input ? _inputs : _outputs);

    /// <summary>模型重新编译时比较实际参数合同，数量相同但类型、维度或可选尾部变化也不能复用旧实例绑定。</summary>
    internal bool HasSameSignature(UaMethod other)
    {
        if (OptionalInputCount != other.OptionalInputCount || _inputs.Length != other._inputs.Length || _outputs.Length != other._outputs.Length) return false;
        return SameArguments(_inputs, other._inputs) && SameArguments(_outputs, other._outputs);
    }

    /// <summary>参数描述和维度参与合同相等，空和零长度维度都表示未提供限制。</summary>
    private static bool SameArguments(Argument[] left, Argument[] right)
    {
        for (var index = 0; index < left.Length; index++)
            if (left[index].Name != right[index].Name || left[index].DataType != right[index].DataType || left[index].ValueRank != right[index].ValueRank
                || left[index].Description != right[index].Description || !left[index].ArrayDimensions.AsSpan().SequenceEqual(right[index].ArrayDimensions)) return false;
        return true;
    }

    /// <summary>
    /// 是否允许执行业务，关闭后协议返回 BadNotExecutable。
    /// </summary>
    public bool Executable
    {
        get
        {
            return Volatile.Read(ref _executable) != 0;
        }
        set
        {
            Volatile.Write(ref _executable, value ? 1 : 0);
        }
    }

    /// <summary>
    /// 当前匿名身份是否获准执行，拒绝时返回 BadUserAccessDenied。
    /// </summary>
    public bool UserExecutable
    {
        get
        {
            return Volatile.Read(ref _userExecutable) != 0;
        }
        set
        {
            Volatile.Write(ref _userExecutable, value ? 1 : 0);
        }
    }

    /// <summary>
    /// 复制可变的协议参数模型并检查签名自身，运行中的验证不再遍历声明来源。
    /// </summary>
    private static Argument[] SnapshotArguments(Argument[]? arguments)
    {
        if (arguments == null || arguments.Length == 0)
        {
            return Array.Empty<Argument>();
        }

        if (arguments.Length > 10000)
        {
            throw new ArgumentException("UA method argument limit exceeded.", nameof(arguments));
        }

        var names = new HashSet<string>(StringComparer.Ordinal);
        var snapshot = new Argument[arguments.Length];
        for (var index = 0; index < snapshot.Length; index++)
        {
            var argument = arguments[index];
            if (argument == null || string.IsNullOrEmpty(argument.Name) || !names.Add(argument.Name)
                || argument.DataType.IsNull || argument.ValueRank < UaValueRanks.ScalarOrOneDimension || argument.ValueRank > 100
                || argument.ArrayDimensions is { Length: > 0 } dimensions
                    && (argument.ValueRank <= 0 || dimensions.Length != argument.ValueRank))
            {
                throw new ArgumentException("Invalid UA method argument definition.", nameof(arguments));
            }

            snapshot[index] = new Argument
            {
                Name = argument.Name,
                DataType = argument.DataType,
                ValueRank = argument.ValueRank,
                ArrayDimensions = argument.ArrayDimensions?.AsSpan().ToArray(),
                Description = argument.Description
            };
        }

        return snapshot;
    }

    /// <summary>
    /// 编码参数属性的稳定快照，客户端可以按 HasProperty 浏览并读取标准 Argument 数组。
    /// </summary>
    internal UaNode CreateArgumentsNode(UaNodeId nodeId, bool input, UaNodeOptions? options = null)
    {
        var arguments = input ? _inputs : _outputs;
        var encoded = new UaExtensionObject[arguments.Length];
        for (var index = 0; index < arguments.Length; index++)
        {
            encoded[index] = UaMessageEncoding.EncodeExtension(arguments[index]);
        }

        var name = input ? "InputArguments" : "OutputArguments";
        return new UaNode(nodeId, NodeClass.Variable, new UaQualifiedName(0, name), new UaLocalizedText(name),
            UaNodeIds.Argument, new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, encoded, true)),
            valueRank: UaValueRanks.OneDimension, typeDefinition: UaNodeIds.PropertyType, options: options);
    }

    /// <summary>
    /// 可选描述节点的浏览名对应尾部参数名称，实际参数签名仍由 InputArguments 给出。
    /// </summary>
    internal UaNode CreateOptionalInputNode(UaNodeId nodeId, int optionalIndex, UaNodeOptions? options = null)
    {
        var argument = OptionalInput(optionalIndex);
        return new UaNode(nodeId, NodeClass.Variable, new UaQualifiedName(0, argument.Name),
            new UaLocalizedText(argument.Name), argument.DataType, valueRank: argument.ValueRank,
            typeDefinition: UaNodeIds.BaseDataVariableType, options: options);
    }

    /// <summary>只读签名描述供模型事务校验和实例元数据共用，返回值不泄漏可变Argument对象。</summary>
    internal (string Name, UaNodeId DataType, int ValueRank) OptionalInput(int optionalIndex)
    {
        if ((uint)optionalIndex >= (uint)OptionalInputCount) throw new ArgumentOutOfRangeException(nameof(optionalIndex));
        var argument = _inputs[_inputs.Length - OptionalInputCount + optionalIndex];
        return (argument.Name!, argument.DataType, argument.ValueRank);
    }

    /// <summary>
    /// 检查个数与逐输入合同后执行委托，单项业务错误不会逃逸为整个批次的失败。
    /// </summary>
    internal ValueTask<CallMethodResult> InvokeAsync(UaAddressSpace addressSpace, UaMethodContext context,
        CancellationToken cancellationToken)
    {
        var pending = InvokeCoreAsync(addressSpace, context, cancellationToken);
        if (Completed == null) return pending;
        if (pending.IsCompletedSuccessfully)
        {
            var result = pending.Result;
            Completed(context, result);
            return ValueTask.FromResult(result);
        }
        return ObserveAsync(pending, context);
    }

    /// <summary>异步方法仅在真实完成后报告结果，取消继续传播且不制造已完成诊断。</summary>
    private async ValueTask<CallMethodResult> ObserveAsync(ValueTask<CallMethodResult> pending, UaMethodContext context)
    {
        var result = await pending.ConfigureAwait(false);
        Completed!(context, result);
        return result;
    }

    /// <summary>实际输入、业务回调和输出验证先完成，观察器不会获得未规范化的返回正文。</summary>
    private async ValueTask<CallMethodResult> InvokeCoreAsync(UaAddressSpace addressSpace, UaMethodContext context,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Executable)
        {
            return new CallMethodResult
            {
                StatusCode = UaStatusCodes.BadNotExecutable
            };
        }

        if (!UserExecutable)
        {
            return new CallMethodResult
            {
                StatusCode = UaStatusCodes.BadUserAccessDenied
            };
        }

        var supplied = context.InputArguments.Length;
        if (supplied < _inputs.Length - OptionalInputCount)
        {
            return new CallMethodResult
            {
                StatusCode = UaStatusCodes.BadArgumentsMissing
            };
        }

        if (supplied > _inputs.Length)
        {
            return new CallMethodResult
            {
                StatusCode = UaStatusCodes.BadTooManyArguments
            };
        }

        uint[]? errors = null;
        for (var index = 0; index < supplied; index++)
        {
            if (!addressSpace.MatchesArgument(context.InputArguments.Span[index], _inputs[index], CallEnvelopeDepth))
            {
                errors ??= new uint[supplied];
                errors[index] = UaStatusCodes.BadTypeMismatch;
            }
        }

        if (errors != null)
        {
            return new CallMethodResult
            {
                StatusCode = UaStatusCodes.BadInvalidArgument,
                InputArgumentResults = errors
            };
        }

        if (supplied < _inputs.Length)
        {
            var normalized = new UaVariant[_inputs.Length];
            context.InputArguments.Span.CopyTo(normalized);
            context = context with { InputArguments = normalized, SuppliedInputCount = supplied };
        }

        try
        {
            var result = await _handler(context, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return ValidateResult(addressSpace, result, supplied);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (UaException exception)
        {
            return new CallMethodResult
            {
                StatusCode = exception.StatusCode
            };
        }
        catch (Exception)
        {
            return new CallMethodResult
            {
                StatusCode = UaStatusCodes.BadUnexpectedError
            };
        }
    }

    /// <summary>
    /// 业务返回的成功结果必须符合输出合同；失败结果不携带未定义输出或残缺逐输入数组。
    /// </summary>
    internal CallMethodResult ValidateResult(UaAddressSpace addressSpace, CallMethodResult? result, int supplied)
    {
        if (result == null
            || result.InputArgumentResults is { Length: > 0 } inputResults && inputResults.Length != supplied
            || result.InputArgumentDiagnosticInfos is { Length: > 0 } diagnostics && diagnostics.Length != supplied)
        {
            return new CallMethodResult
            {
                StatusCode = UaStatusCodes.BadUnexpectedError
            };
        }

        if (result.InputArgumentDiagnosticInfos != null)
        {
            foreach (var diagnostic in result.InputArgumentDiagnosticInfos)
            {
                if (!UaAddressSpace.HasValidDiagnosticInfo(diagnostic, CallEnvelopeDepth))
                {
                    return new CallMethodResult
                    {
                        StatusCode = UaStatusCodes.BadUnexpectedError
                    };
                }
            }
        }

        var status = result.StatusCode;
        if (result.InputArgumentResults != null)
        {
            foreach (var error in result.InputArgumentResults)
            {
                if ((error & UaStatusCodeMasks.BadSeverity) != 0 && (status & UaStatusCodeMasks.BadSeverity) == 0)
                {
                    status = UaStatusCodes.BadInvalidArgument;
                    break;
                }
            }
        }

        if ((status & UaStatusCodeMasks.BadSeverity) != 0)
        {
            return new CallMethodResult
            {
                StatusCode = status,
                InputArgumentResults = result.InputArgumentResults,
                InputArgumentDiagnosticInfos = result.InputArgumentDiagnosticInfos
            };
        }

        var outputs = result.OutputArguments ?? Array.Empty<UaVariant>();
        if (outputs.Length != _outputs.Length)
        {
            return new CallMethodResult
            {
                StatusCode = UaStatusCodes.BadUnexpectedError
            };
        }

        for (var index = 0; index < outputs.Length; index++)
        {
            if (!addressSpace.MatchesArgument(outputs[index], _outputs[index], CallEnvelopeDepth))
            {
                return new CallMethodResult
                {
                    StatusCode = UaStatusCodes.BadUnexpectedError
                };
            }
        }

        return result;
    }
}
