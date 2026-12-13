using System;
using System.Buffers;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.Validation;

/// <summary>
/// 用相同公开 API 验证 JIT、裁剪与 NativeAOT 发布物的真实协议行为。
/// </summary>
internal static class Program
{
    /// <summary>
    /// 基础精度验收的业务变量身份，与标准命名空间编号分开。
    /// </summary>
    private static readonly UaNodeId ValueNodeId = new("Value", 1);

    /// <summary>
    /// 运行时结构变量在安装、发现和写回之间保持同一节点身份。
    /// </summary>
    private static readonly UaNodeId RuntimeValueNodeId = new("RuntimeValue", 1);

    /// <summary>
    /// 范围读写验收独占的二维数组变量。
    /// </summary>
    private static readonly UaNodeId RangeValueNodeId = new("RangeValue", 1);

    /// <summary>
    /// 启动独立服务和客户端，完成基础值与发布后发现模型的读写，失败返回非零退出码。
    /// </summary>
    private static async Task<int> Main(string[] args)
    {
        try
        {
            SecurityPrimitiveValidation.Verify();
            SecurityChunkValidation.Verify();
            CertificateValidation.Verify();
            await SecurityHandshakeValidation.VerifyAsync();
            var endpoint = args.Length == 0 ? "opc.tcp://127.0.0.1:48490/validation" : args[0];
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var historyOptions = SampleHistoricalConfiguration.CreateOptions();
            using var history = new UaMemoryHistoryStore(historyOptions);
            await using var server = new UaServer { HistoryStore = history, HistoryOptions = historyOptions };
            server.AddressSpace.AddNode(new UaNode(ValueNodeId, NodeClass.Variable,
                new UaQualifiedName(1, "Value"), new UaLocalizedText("Value"), UaNodeIds.UInt64,
                new UaDataValue(new UaVariant(UaBuiltInType.UInt64, ulong.MaxValue))));
            AddRuntimeModel(server);
            SampleGeneratedModel.Install(server);
            SampleBinaryModel.Install(server);
            SampleCSharpModel.Install(server);
            SampleXmlCodec.Install(server);
            SampleDecimal.Install(server);
            SampleHistory.Install(server);
            SampleHistoricalConfiguration.Install(server);
            SampleAggregateMonitoring.Install(server);
            SampleAggregateInitialHistory.Install(server);
            SampleAnnotationMonitoring.Install(server);
            await server.StartAsync(endpoint, timeout.Token);
            await using var client = new UaClient
            {
                OperationTimeout = (int)TimeSpan.FromMinutes(1).TotalMilliseconds
            };
            await client.ConnectAsync(endpoint, timeout.Token);
            await client.OpenSessionAsync(timeout.Token);
            var read = await client.ReadAsync(new ReadRequest
            {
                TimestampsToReturn = TimestampsToReturn.Neither,
                NodesToRead = new[] { new ReadValueId { NodeId = ValueNodeId, AttributeId = UaAttributeIds.Value } }
            }, timeout.Token);
            if (read.Results is not { Length: 1 } || read.Results[0].StatusCode != UaStatusCodes.Good
                || read.Results[0].Value?.Value is not ulong value || value != ulong.MaxValue)
            {
                throw new InvalidOperationException("Standalone UA value verification failed.");
            }

            Console.WriteLine("PASS: TCP, UASC None, Session, source-generated Read and UInt64 precision.");
            await VerifyDiscoveredValueAsync(client, timeout.Token);
            Console.WriteLine("PASS: runtime DataTypeDefinition discovery, optional fields, Union and structure write/read.");
            await SampleGeneratedModel.VerifyAsync(client, timeout.Token);
            Console.WriteLine("PASS: NodeSet source-generated typed model, URI binding, direct Binary/JSON codecs and TCP read/write.");
            await SampleBinaryModel.VerifyAsync(client, timeout.Token);
            Console.WriteLine("PASS: BSD source-generated model, explicit identities, direct Binary/JSON codecs, independent arrays and TCP read/write.");
            await SampleCSharpModel.VerifyAsync(client, timeout.Token);
            Console.WriteLine("PASS: C# source-generated model, direct Binary/JSON codecs, independent URI binding, presence and discovered TCP values.");
            SampleModelLifecycle.Verify();
            Console.WriteLine("PASS: atomic type-model replacement, stable versions, retired values and model removal.");
            SampleJsonCodec.Verify();
            Console.WriteLine("PASS: source-generated Compact JSON services and business models, UInt64 matrix precision, URI identity and owned unknown bodies.");
            await SampleXmlCodec.VerifyAsync(server, client, timeout.Token);
            Console.WriteLine("PASS: source-generated standard XML services, owned UInt64 matrix, exact Binary/XML data encoding and partial error recovery.");
            await SampleDecimal.VerifyAsync(client, timeout.Token);
            Console.WriteLine("PASS: source-generated arbitrary-precision Decimal, exact scale, XML read and Binary write/read over TCP.");
            await SampleHistory.WriteAsync(client, timeout.Token);
            await SampleHistory.VerifyAsync(client, timeout.Token);
            await SampleHistoryCapabilities.VerifyAsync(client, timeout.Token);
            Console.WriteLine("PASS: standard history capabilities, exact 37 history and 37 live aggregate objects with an annotation provider over TCP.");
            await SampleHistoricalConfiguration.VerifyAsync(client, timeout.Token);
            Console.WriteLine("PASS: exact per-variable history interpolation, aggregate defaults and standard configuration bindings over TCP.");
            await SampleAggregateMonitoring.VerifyAsync(client, timeout.Token);
            Console.WriteLine("PASS: source-generated AggregateFilter revision, live average and exact interval timestamps over TCP.");
            await SampleAggregateInitialHistory.VerifyAsync(client, timeout.Token);
            Console.WriteLine("PASS: paged aggregate initial history, exact completed interval values and timestamps over TCP.");
            await SampleAnnotationMonitoring.VerifyAsync(client, timeout.Token);
            Console.WriteLine("PASS: independent annotation history, exact initial and live counts, deletion, republishing and unchanged parent data over TCP.");
            Console.WriteLine("PASS: source-generated history services, partial updates, stable raw pages, modification records and at-time interpolation over TCP.");
            await VerifyBrowsePathAsync(client, timeout.Token);
            Console.WriteLine("PASS: source-generated path service and complete local target resolution.");
            await VerifyIndexRangeAsync(client, timeout.Token);
            Console.WriteLine("PASS: source-generated UInt64 matrix range read/write, shape and per-item errors.");
            await VerifyMethodsAsync(server, client, timeout.Token);
            Console.WriteLine("PASS: method metadata, mixed Call results, nested output isolation and standard Cancel.");
            await VerifyCallEncodingLimitsAsync(server, client, timeout.Token);
            Console.WriteLine("PASS: whole-response diagnostic and Variant depth boundaries, per-operation isolation and recovery.");
            await VerifyCallFieldLimitsAsync(server, client, timeout.Token);
            Console.WriteLine("PASS: source-generated field validation, UTF-8 byte boundaries, aggregate fault and recovery.");
            VerifyValueStorage();
            Console.WriteLine("PASS: compact scalar storage, typed source-generated access, null presence and timestamp extremes.");
            VerifyValueSnapshots();
            Console.WriteLine("PASS: source-generated value snapshots, nested ownership, content comparison and cycle limits.");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
    }

    /// <summary>
    /// 原生发布物实际执行字段静态分派、严格文本及总响应配额，错误结果不关闭真实连接。
    /// </summary>
    private static async Task VerifyCallFieldLimitsAsync(UaServer server, UaClient client, CancellationToken cancellationToken)
    {
        var methodId = new UaNodeId("FieldLimits", 1);
        var maximum = UaEncodingLimits.Default.MaxByteStringLength;
        var payload = new byte[maximum];
        var outputs = new[]
        {
            UaVariant.FromInt32(42),
            new UaVariant(UaBuiltInType.String, new[] { "invalid\ud800" }, true),
            new UaVariant(UaBuiltInType.ByteString, new byte[maximum + 1]),
            new UaVariant(UaBuiltInType.Byte, new byte[UaEncodingLimits.Default.MaxArrayLength + 1], true),
            new UaVariant(UaBuiltInType.DiagnosticInfo, new UaDiagnosticInfo { AdditionalInfo = "invalid\udfff" }),
            new UaVariant(UaBuiltInType.DataValue, new UaDataValue(new UaVariant(UaBuiltInType.QualifiedName,
                new UaQualifiedName(1, "invalid\ud800")))),
            new UaVariant(UaBuiltInType.String, new string('界', maximum / 3 + 1)),
            new UaVariant(UaBuiltInType.String, new string('界', maximum / 3) + "a"),
            new UaVariant(UaBuiltInType.ByteString, payload)
        };
        var method = new UaMethod(new[]
        {
            new Argument { Name = "Case", DataType = UaNodeIds.Int32, ValueRank = UaValueRanks.Scalar }
        }, new[]
        {
            new Argument { Name = "Result", DataType = UaNodeIds.BaseDataType, ValueRank = UaValueRanks.Any }
        }, (context, _) => ValueTask.FromResult(new CallMethodResult
        {
            OutputArguments = new[] { outputs[context.InputArguments.Span[0].GetInt32()] }
        }));
        server.AddressSpace.AddMethod(UaNodeIds.ObjectsFolder, new UaNode(methodId, NodeClass.Method,
            new UaQualifiedName(1, "FieldLimits"), new UaLocalizedText("FieldLimits"), method: method),
            new UaNodeId("FieldLimits.InputArguments", 1), new UaNodeId("FieldLimits.OutputArguments", 1));
        var requests = new CallMethodRequest[8];
        for (var index = 0; index < requests.Length; index++)
        {
            requests[index] = MethodRequest(methodId, index);
        }

        var response = await client.CallAsync(new CallRequest { MethodsToCall = requests }, cancellationToken);
        if (response.Results is not { Length: 8 } results || results[0].StatusCode != UaStatusCodes.Good
            || results[0].OutputArguments is not { Length: 1 } first || first[0].GetInt32() != 42)
        {
            throw new InvalidOperationException("AOT field result count or leading value is incorrect.");
        }

        for (var index = 1; index < results.Length - 1; index++)
        {
            if (results[index].StatusCode != UaStatusCodes.BadUnexpectedError || results[index].OutputArguments is { Length: > 0 })
            {
                throw new InvalidOperationException("AOT malformed or oversized field was not isolated.");
            }
        }

        var last = results[^1];
        if (last.StatusCode != UaStatusCodes.Good || last.OutputArguments is not { Length: 1 } tail
            || tail[0].Type != UaBuiltInType.String || tail[0].Value is not string text || text.Length != maximum / 3 + 1
            || text[^1] != 'a' || text != (string)outputs[7].Value!)
        {
            throw new InvalidOperationException("AOT exact UTF-8 field boundary was not preserved.");
        }

        try
        {
            await client.CallAsync(new CallRequest
            {
                MethodsToCall = new[] { MethodRequest(methodId, 8), MethodRequest(methodId, 8), MethodRequest(methodId, 8), MethodRequest(methodId, 8) }
            }, cancellationToken);
            throw new InvalidOperationException("AOT aggregate response quota was not enforced.");
        }
        catch (UaException exception) when (exception.StatusCode == UaStatusCodes.BadResponseTooLarge)
        {
        }

        var recovered = await client.CallAsync(new CallRequest { MethodsToCall = new[] { MethodRequest(methodId, 0) } }, cancellationToken);
        if (recovered.Results is not { Length: 1 } recoveredResults || recoveredResults[0].StatusCode != UaStatusCodes.Good
            || recoveredResults[0].OutputArguments is not { Length: 1 } value || value[0].GetInt32() != 42)
        {
            throw new InvalidOperationException("AOT channel did not recover after a response quota fault.");
        }
    }

    /// <summary>
    /// 原生发布物实际执行快照静态分派，修改来源后再编码快照，独立核对深层所有权与递归限制。
    /// </summary>
    private static void VerifyValueSnapshots()
    {
        var numbers = new[] { ulong.MaxValue, 2UL, 3UL, 4UL };
        var dimensions = new[] { 2, 2 };
        var bytes = new byte[] { 7, 8 };
        var elements = new[]
        {
            new UaVariant(UaBuiltInType.UInt64, numbers, true, dimensions),
            new UaVariant(UaBuiltInType.ByteString, new byte[]?[] { null, Array.Empty<byte>(), bytes }, true),
            new UaVariant(UaBuiltInType.DataValue, new UaDataValue(UaVariant.FromDouble(double.NaN), UaStatusCodes.Uncertain)),
            new UaVariant(UaBuiltInType.DiagnosticInfo, new UaDiagnosticInfo
            {
                AdditionalInfo = "outer", InnerDiagnosticInfo = new UaDiagnosticInfo { AdditionalInfo = "inner" }
            })
        };
        var original = new UaVariant(UaBuiltInType.Variant, elements, true);
        var expected = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(expected);
        writer.WriteVariant(original);
        var snapshot = UaValueOperations.Clone(original);
        if (!UaValueOperations.ContentEquals(original, snapshot)
            || !UaValueOperations.ContentEquals(UaVariant.FromDouble(-0d), UaVariant.FromDouble(0d))
            || UaValueOperations.ContentEquals(new UaDataValue(null), new UaDataValue(default(UaVariant))))
            throw new InvalidOperationException("AOT value content comparison failed.");
        numbers[0] = 0;
        dimensions[0] = 1;
        bytes[0] = 0;
        elements[0] = default;
        var actual = new ArrayBufferWriter<byte>();
        writer = new UaBinaryWriter(actual);
        writer.WriteVariant(snapshot);
        if (!expected.WrittenSpan.SequenceEqual(actual.WrittenSpan) || UaValueOperations.ContentEquals(original, snapshot))
            throw new InvalidOperationException("AOT value snapshot ownership failed.");
        var cycle = new UaVariant[1];
        var cyclic = new UaVariant(UaBuiltInType.Variant, cycle, true);
        cycle[0] = cyclic;
        try
        {
            UaValueOperations.Clone(cyclic, new UaEncodingLimits(maxDepth: 4));
        }
        catch (UaException exception) when (exception.StatusCode == UaStatusCodes.BadEncodingLimitsExceeded)
        {
            return;
        }
        throw new InvalidOperationException("AOT value snapshot cycle was not rejected.");
    }

    /// <summary>
    /// 原生发布物实际执行紧凑值路径，独立核对 UInt64、浮点原始位、空值存在位和边界时标。
    /// </summary>
    private static void VerifyValueStorage()
    {
        var nan = BitConverter.Int64BitsToDouble(0x7ff8000000000042L);
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        writer.WriteVariant(UaVariant.FromUInt64(ulong.MaxValue));
        writer.WriteVariant(UaVariant.FromDouble(nan));
        writer.WriteDataValue(default);
        writer.WriteDataValue(new UaDataValue(default(UaVariant), SourceTimestamp: DateTime.MinValue,
            ServerTimestamp: DateTime.MaxValue, SourcePicoseconds: 123, ServerPicoseconds: 456));
        var reader = new UaBinaryReader(buffer.WrittenSpan);
        if (reader.ReadVariant().GetUInt64() != ulong.MaxValue
            || BitConverter.DoubleToInt64Bits(reader.ReadVariant().GetDouble()) != BitConverter.DoubleToInt64Bits(nan)
            || reader.ReadDataValue().Value.HasValue)
        {
            throw new InvalidOperationException("Compact scalar or missing-value verification failed.");
        }

        var value = reader.ReadDataValue();
        reader.EnsureEnd();
        if (!value.Value.HasValue || value.Value.Value != default(UaVariant)
            || value.SourceTimestamp != DateTime.MinValue || value.ServerTimestamp != DateTime.MaxValue
            || value.SourcePicoseconds != 123 || value.ServerPicoseconds != 456)
        {
            throw new InvalidOperationException("Compact DataValue presence or timestamp verification failed.");
        }

        foreach (var kind in new[] { DateTimeKind.Unspecified, DateTimeKind.Utc, DateTimeKind.Local })
        {
            var time = new DateTime(DateTime.MaxValue.Ticks, kind);
            var scalar = UaVariant.FromDateTime(time);
            var copy = value with { SourceTimestamp = time, Value = scalar };
            if (scalar.GetDateTime().ToBinary() != time.ToBinary() || copy.SourceTimestamp!.Value.ToBinary() != time.ToBinary()
                || copy.Value!.Value.GetDateTime().ToBinary() != time.ToBinary())
            {
                throw new InvalidOperationException("Compact DateTime raw-kind verification failed.");
            }
        }
    }

    /// <summary>
    /// 仅在服务器运行时定义自定义结构；这些类型没有进入客户端生成器输入或生成 CLR 模型。
    /// </summary>
    private static void AddRuntimeModel(UaServer server)
    {
        var choice = new UaTypeDescriptor(new UaNodeId("Choice", 1), new UaNodeId("Choice.Binary", 1), "Choice", UaTypeKind.Union,
            new[] { new UaFieldDescriptor("Text", UaNodeIds.String), new UaFieldDescriptor("Number", UaNodeIds.UInt64) });
        var sample = new UaTypeDescriptor(new UaNodeId("Sample", 1), new UaNodeId("Sample.Binary", 1), "Sample", UaTypeKind.OptionalStructure,
            new[] { new UaFieldDescriptor("Choice", choice.DataTypeId), new UaFieldDescriptor("Note", UaNodeIds.String, IsOptional: true),
                new UaFieldDescriptor("Samples", UaNodeIds.Int32, IsArray: true, ArrayRank: 2) });
        var registry = new UaComplexTypeRegistry();
        registry.Register(new[] { choice, sample });
        server.AddressSpace.AddNode(new UaNode(choice.DataTypeId, NodeClass.DataType, new UaQualifiedName(1, choice.Name), new UaLocalizedText(choice.Name),
            dataTypeDefinition: new StructureDefinition
            {
                DefaultEncodingId = choice.BinaryEncodingId,
                StructureType = StructureType.Union,
                BaseDataType = UaNodeIds.Union,
                Fields = new[] { new StructureField { Name = "Text", DataType = UaNodeIds.String, ValueRank = UaValueRanks.Scalar },
                    new StructureField { Name = "Number", DataType = UaNodeIds.UInt64, ValueRank = UaValueRanks.Scalar } }
            }));
        server.AddressSpace.AddNode(new UaNode(sample.DataTypeId, NodeClass.DataType, new UaQualifiedName(1, sample.Name), new UaLocalizedText(sample.Name),
            dataTypeDefinition: new StructureDefinition
            {
                DefaultEncodingId = sample.BinaryEncodingId,
                StructureType = StructureType.StructureWithOptionalFields,
                BaseDataType = UaNodeIds.Structure,
                Fields = new[] { new StructureField { Name = "Choice", DataType = choice.DataTypeId, ValueRank = UaValueRanks.Scalar },
                    new StructureField { Name = "Note", DataType = UaNodeIds.String, ValueRank = UaValueRanks.Scalar, IsOptional = true },
                    new StructureField { Name = "Samples", DataType = UaNodeIds.Int32, ValueRank = UaValueRanks.TwoDimensions } }
            }));
        server.AddressSpace.AddReference(UaNodeIds.Union, UaNodeIds.HasSubtype, choice.DataTypeId);
        server.AddressSpace.AddReference(UaNodeIds.Structure, UaNodeIds.HasSubtype, sample.DataTypeId);
        server.AddressSpace.AddNode(new UaNode(choice.BinaryEncodingId, NodeClass.Object,
            new UaQualifiedName(0, "Default Binary"), new UaLocalizedText("Default Binary")));
        server.AddressSpace.AddNode(new UaNode(sample.BinaryEncodingId, NodeClass.Object,
            new UaQualifiedName(0, "Default Binary"), new UaLocalizedText("Default Binary")));
        server.AddressSpace.AddReference(choice.DataTypeId, UaNodeIds.HasEncoding, choice.BinaryEncodingId);
        server.AddressSpace.AddReference(sample.DataTypeId, UaNodeIds.HasEncoding, sample.BinaryEncodingId);
        var value = new UaStructureValue(sample)
        {
            [0] = new UaStructureValue(choice) { [1] = ulong.MaxValue },
            [2] = new UaMatrix(new[] { int.MinValue, 1, 2, int.MaxValue }, new[] { 2, 2 })
        };
        server.AddressSpace.AddNode(new UaNode(RuntimeValueNodeId, NodeClass.Variable, new UaQualifiedName(1, "RuntimeValue"), new UaLocalizedText("RuntimeValue"),
            sample.DataTypeId, new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, registry.Encode(value))), writable: true));
        server.AddressSpace.AddNode(new UaNode(RangeValueNodeId, NodeClass.Variable,
            new UaQualifiedName(1, "RangeValue"), new UaLocalizedText("RangeValue"), UaNodeIds.UInt64,
            new UaDataValue(new UaVariant(UaBuiltInType.UInt64, new[] { 0UL, ulong.MaxValue, 2UL, 3UL, 4UL, 5UL }, true, new[] { 2, 3 })), true, UaValueRanks.TwoDimensions));
    }

    /// <summary>
    /// 客户端从变量 DataType 属性开始发现，修改运行时值后通过协议写回并再次读取核对。
    /// </summary>
    private static async Task VerifyDiscoveredValueAsync(UaClient client, CancellationToken cancellationToken)
    {
        var read = await client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { new ReadValueId { NodeId = RuntimeValueNodeId, AttributeId = UaAttributeIds.DataType },
                new ReadValueId { NodeId = RuntimeValueNodeId, AttributeId = UaAttributeIds.Value } }
        }, cancellationToken);
        if (read.Results is not { Length: 2 } || read.Results[0].Value?.Value is not UaNodeId typeId
            || read.Results[1].Value?.Value is not UaExtensionObject extension)
        {
            throw new InvalidOperationException("Runtime model attributes were not returned.");
        }

        using var loader = new UaComplexTypeLoader(client);
        await loader.LoadAsync(typeId, cancellationToken);
        var value = loader.Registry.Decode(extension) ?? throw new InvalidOperationException("Discovered model could not decode the value.");
        if (value["Choice"] is not UaStructureValue choice || choice["Number"] is not ulong number
            || number != ulong.MaxValue || value.IsPresent(1)
            || value["Samples"] is not UaMatrix matrix || !matrix.Dimensions.SequenceEqual(new[] { 2, 2 })
            || matrix.Values is not int[] samples || !samples.AsSpan().SequenceEqual(new[] { int.MinValue, 1, 2, int.MaxValue }))
        {
            throw new InvalidOperationException("Discovered Union or optional field value is incorrect.");
        }

        choice["Text"] = "AOT runtime model";
        value["Note"] = null;
        value["Samples"] = new UaMatrix(Array.Empty<int>(), new[] { -1, 2 });
        var written = await client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[] { new WriteValue { NodeId = RuntimeValueNodeId, AttributeId = UaAttributeIds.Value,
                Value = new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, loader.Registry.Encode(value))) } }
        }, cancellationToken);
        if (written.Results is not { Length: 1 } || written.Results[0] != UaStatusCodes.Good)
        {
            throw new InvalidOperationException("Discovered structure write failed.");
        }

        var verified = await client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { new ReadValueId { NodeId = RuntimeValueNodeId, AttributeId = UaAttributeIds.Value } }
        }, cancellationToken);
        var result = loader.Registry.Decode((UaExtensionObject)verified.Results![0].Value!.Value.Value!)!;
        if (!result.IsPresent(1) || result["Note"] != null || result["Choice"] is not UaStructureValue resultChoice
            || resultChoice.UnionSwitch != 1 || resultChoice["Text"] is not "AOT runtime model"
            || result["Samples"] is not UaMatrix resultMatrix || resultMatrix.Values.Length != 0
            || !resultMatrix.Dimensions.SequenceEqual(new[] { 0, 2 }))
        {
            throw new InvalidOperationException("Discovered structure read-back failed.");
        }
    }

    /// <summary>
    /// 通过真实 TCP 调用生成服务，验证浏览路径的节点身份与完整匹配标记。
    /// </summary>
    private static async Task VerifyBrowsePathAsync(UaClient client, CancellationToken cancellationToken)
    {
        var response = await client.TranslateBrowsePathsToNodeIdsAsync(new TranslateBrowsePathsToNodeIdsRequest
        {
            BrowsePaths = new[]
            {
                new BrowsePath
                {
                    StartingNode = UaNodeIds.RootFolder,
                    RelativePath = new RelativePath
                    {
                        Elements = new[] { new RelativePathElement { TargetName = new UaQualifiedName(0, "Objects") } }
                    }
                }
            }
        }, cancellationToken);
        if (response.Results is not { Length: 1 } || response.Results[0].StatusCode != UaStatusCodes.Good
            || response.Results[0].Targets is not { Length: 1 } targets || targets[0].TargetId.NodeId != UaNodeIds.ObjectsFolder
            || targets[0].RemainingPathIndex != uint.MaxValue)
        {
            throw new InvalidOperationException("Browse path target verification failed.");
        }
    }

    /// <summary>
    /// 原生发布物验证方法分派、坏输出隔离与取消后继续请求，业务模型在服务器侧运行时安装。
    /// </summary>
    private static async Task VerifyMethodsAsync(UaServer server, UaClient client, CancellationToken cancellationToken)
    {
        var methodId = new UaNodeId("Aot.Double", 1);
        var inputId = new UaNodeId("Aot.Double.InputArguments", 1);
        var outputId = new UaNodeId("Aot.Double.OutputArguments", 1);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var method = new UaMethod(new[]
        {
            new Argument
            {
                Name = "Input",
                DataType = UaNodeIds.Int32,
                ValueRank = UaValueRanks.Scalar
            }
        }, new[]
        {
            new Argument
            {
                Name = "Result",
                DataType = UaNodeIds.BaseDataType,
                ValueRank = UaValueRanks.Scalar
            }
        }, async (context, token) =>
        {
            var number = (int)context.InputArguments.Span[0].Value!;
            if (number == -1)
            {
                entered.TrySetResult();
                try
                {
                    await release.Task.WaitAsync(token);
                }
                finally
                {
                    cancelled.TrySetResult(token.IsCancellationRequested);
                }
            }

            return new CallMethodResult
            {
                OutputArguments = new[]
                {
                    number == -2
                        ? new UaVariant(UaBuiltInType.DataValue, new UaDataValue(new UaVariant(UaBuiltInType.Int32, 1L)))
                        : new UaVariant(UaBuiltInType.Int32, number * 2)
                }
            };
        });
        server.AddressSpace.AddMethod(UaNodeIds.ObjectsFolder, new UaNode(methodId, NodeClass.Method,
            new UaQualifiedName(1, "Double"), new UaLocalizedText("Double"), method: method), inputId, outputId);
        var metadata = await client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[]
            {
                new ReadValueId
                {
                    NodeId = inputId,
                    AttributeId = UaAttributeIds.Value
                }
            }
        }, cancellationToken);
        if (metadata.Results is not { Length: 1 } || metadata.Results[0].StatusCode != UaStatusCodes.Good
            || metadata.Results[0].Value?.Value is not UaExtensionObject[] { Length: 1 } arguments
            || UaMessageEncoding.DecodeExtension(arguments[0]) is not Argument argument
            || argument.DataType != UaNodeIds.Int32 || argument.ValueRank != UaValueRanks.Scalar)
        {
            throw new InvalidOperationException("AOT method metadata verification failed.");
        }

        var response = await client.CallAsync(new CallRequest
        {
            MethodsToCall = new[] { MethodRequest(methodId, 21), MethodRequest(methodId, -2), MethodRequest(methodId, 5) }
        }, cancellationToken);
        if (response.Results is not { Length: 3 } || response.Results[0].StatusCode != UaStatusCodes.Good
            || response.Results[0].OutputArguments![0].Value is not 42
            || response.Results[1].StatusCode != UaStatusCodes.BadUnexpectedError
            || response.Results[2].StatusCode != UaStatusCodes.Good || response.Results[2].OutputArguments![0].Value is not 10)
        {
            throw new InvalidOperationException("AOT method result isolation verification failed.");
        }

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var pending = client.CallAsync(new CallRequest
        {
            MethodsToCall = new[] { MethodRequest(methodId, -1) }
        }, cancel.Token).AsTask();
        await entered.Task.WaitAsync(cancellationToken);
        cancel.Cancel();
        try
        {
            await pending;
            throw new InvalidOperationException("AOT method ignored client cancellation.");
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
        }

        if (!await cancelled.Task.WaitAsync(cancellationToken))
        {
            throw new InvalidOperationException("AOT server did not observe standard Cancel.");
        }

        var recovered = await client.CallAsync(new CallRequest
        {
            MethodsToCall = new[] { MethodRequest(methodId, 7) }
        }, cancellationToken);
        if (recovered.Results is not { Length: 1 } || recovered.Results[0].StatusCode != UaStatusCodes.Good
            || recovered.Results[0].OutputArguments![0].Value is not 14)
        {
            throw new InvalidOperationException("AOT method did not recover after cancellation.");
        }
    }

    /// <summary>
    /// 验收方法请求固定对象关系与具名方法身份，整数仅作为业务输入值。
    /// </summary>
    private static CallMethodRequest MethodRequest(UaNodeId methodId, int value)
    {
        return new CallMethodRequest
        {
            ObjectId = UaNodeIds.ObjectsFolder,
            MethodId = methodId,
            InputArguments = new[] { new UaVariant(UaBuiltInType.Int32, value) }
        };
    }

    /// <summary>
    /// 原生宿主分别触发诊断与嵌套 Variant 的完整包络临界值，拒绝超限项而保留同批及后继结果。
    /// </summary>
    private static async Task VerifyCallEncodingLimitsAsync(UaServer server, UaClient client, CancellationToken cancellationToken)
    {
        var methodId = new UaNodeId("EncodingLimits", 1);
        var method = new UaMethod(new[]
        {
            new Argument { Name = "Depth", DataType = UaNodeIds.Int32, ValueRank = UaValueRanks.Scalar }
        }, new[]
        {
            new Argument { Name = "Result", DataType = UaNodeIds.BaseDataType, ValueRank = UaValueRanks.Any }
        }, (context, _) =>
        {
            var depth = (int)context.InputArguments.Span[0].Value!;
            var value = new UaVariant(UaBuiltInType.Int32, 42);
            UaDiagnosticInfo? diagnostic = null;
            if (depth < 0)
            {
                diagnostic = new UaDiagnosticInfo { AdditionalInfo = "Depth boundary." };
                for (var index = 1; index < -depth; index++)
                {
                    diagnostic = new UaDiagnosticInfo { InnerDiagnosticInfo = diagnostic };
                }
            }
            else
            {
                for (var index = 1; index < depth; index++)
                {
                    value = new UaVariant(UaBuiltInType.Variant, new[] { value }, true);
                }
            }

            return ValueTask.FromResult(new CallMethodResult
            {
                OutputArguments = new[] { value },
                InputArgumentDiagnosticInfos = diagnostic == null ? null : new[] { diagnostic }
            });
        });
        server.AddressSpace.AddMethod(UaNodeIds.ObjectsFolder, new UaNode(methodId, NodeClass.Method,
            new UaQualifiedName(1, "EncodingLimits"), new UaLocalizedText("EncodingLimits"), method: method),
            new UaNodeId("EncodingLimits.InputArguments", 1), new UaNodeId("EncodingLimits.OutputArguments", 1));
        var validDepth = UaEncodingLimits.Default.MaxDepth - 2;
        var depths = new[] { -validDepth, -validDepth - 1, -validDepth, 65, validDepth, validDepth + 1, 1 };
        var calls = new CallMethodRequest[depths.Length];
        for (var index = 0; index < calls.Length; index++)
        {
            calls[index] = MethodRequest(methodId, depths[index]);
        }

        var response = await client.CallAsync(new CallRequest { MethodsToCall = calls }, cancellationToken);
        if (response.Results is not { } results || results.Length != depths.Length)
        {
            throw new InvalidOperationException("AOT depth boundary result count is incorrect.");
        }

        for (var index = 0; index < results.Length; index++)
        {
            var result = results[index];
            if (Math.Abs(depths[index]) > validDepth)
            {
                if (result.StatusCode != UaStatusCodes.BadUnexpectedError
                    || result.OutputArguments is { Length: > 0 } || result.InputArgumentDiagnosticInfos is { Length: > 0 })
                {
                    throw new InvalidOperationException("AOT over-depth operation was not isolated.");
                }

                continue;
            }

            if (result.StatusCode != UaStatusCodes.Good || result.OutputArguments is not { Length: 1 } outputs)
            {
                throw new InvalidOperationException("AOT legal depth operation was rejected.");
            }

            var value = outputs[0];
            if (depths[index] > 0)
            {
                for (var level = 1; level < depths[index]; level++)
                {
                    if (value.Type != UaBuiltInType.Variant || !value.IsArray || value.Value is not UaVariant[] { Length: 1 } nested)
                    {
                        throw new InvalidOperationException("AOT nested Variant shape is incorrect.");
                    }

                    value = nested[0];
                }
            }
            else
            {
                if (result.InputArgumentDiagnosticInfos is not { Length: 1 } diagnostics || diagnostics[0] is not { } diagnostic)
                {
                    throw new InvalidOperationException("AOT legal diagnostic is missing.");
                }

                var count = 1;
                while (diagnostic.InnerDiagnosticInfo != null)
                {
                    count++;
                    diagnostic = diagnostic.InnerDiagnosticInfo;
                }

                if (count != validDepth || diagnostic.AdditionalInfo != "Depth boundary.")
                {
                    throw new InvalidOperationException("AOT diagnostic depth or leaf was truncated.");
                }
            }

            if (value.Type != UaBuiltInType.Int32 || value.IsArray || value.Value is not 42)
            {
                throw new InvalidOperationException("AOT depth boundary leaf is incorrect.");
            }
        }

        var recovered = await client.CallAsync(new CallRequest { MethodsToCall = new[] { MethodRequest(methodId, 1) } }, cancellationToken);
        if (recovered.Results is not { Length: 1 } || recovered.Results[0].StatusCode != UaStatusCodes.Good
            || recovered.Results[0].OutputArguments is not { Length: 1 } recoveredOutputs || recoveredOutputs[0].Value is not 42)
        {
            throw new InvalidOperationException("AOT channel did not recover after depth rejection.");
        }
    }

    /// <summary>
    /// 原生发布物通过真实服务验证范围泛型闭包、无符号精度及失败操作隔离。
    /// </summary>
    private static async Task VerifyIndexRangeAsync(UaClient client, CancellationToken cancellationToken)
    {
        var nodeId = RangeValueNodeId;
        var read = await client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[]
            {
                new ReadValueId
                {
                    NodeId = nodeId,
                    AttributeId = UaAttributeIds.Value,
                    IndexRange = "0:1,1:2"
                },
                new ReadValueId
                {
                    NodeId = nodeId,
                    AttributeId = UaAttributeIds.Value,
                    IndexRange = "2,0"
                }
            }
        }, cancellationToken);
        if (read.Results is not { Length: 2 } || read.Results[0].StatusCode != UaStatusCodes.Good || read.Results[1].StatusCode != UaStatusCodes.BadIndexRangeNoData
            || read.Results[0].Value is not { } selected || selected.Value is not ulong[] elements
            || !elements.AsSpan().SequenceEqual(new[] { ulong.MaxValue, 2UL, 4UL, 5UL })
            || selected.Dimensions is not { } dimensions || !dimensions.AsSpan().SequenceEqual(new[] { 2, 2 }))
        {
            throw new InvalidOperationException("AOT matrix range read verification failed.");
        }

        var write = await client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[]
            {
                new WriteValue
                {
                    NodeId = nodeId,
                    AttributeId = UaAttributeIds.Value,
                    IndexRange = "1,1:2",
                    Value = new UaDataValue(new UaVariant(UaBuiltInType.UInt64, new[] { 7UL, ulong.MaxValue }, true, new[] { 1, 2 }))
                }
            }
        }, cancellationToken);
        if (write.Results is not { Length: 1 } || write.Results[0] != UaStatusCodes.Good)
        {
            throw new InvalidOperationException("AOT matrix range write verification failed.");
        }

        var verified = await client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[]
            {
                new ReadValueId
                {
                    NodeId = nodeId,
                    AttributeId = UaAttributeIds.Value,
                    IndexRange = "1,0:2"
                }
            }
        }, cancellationToken);
        if (verified.Results is not { Length: 1 } || verified.Results[0].StatusCode != UaStatusCodes.Good
            || verified.Results[0].Value?.Value is not ulong[] actual || !actual.AsSpan().SequenceEqual(new[] { 3UL, 7UL, ulong.MaxValue }))
        {
            throw new InvalidOperationException("AOT matrix range read-back verification failed.");
        }
    }
}
