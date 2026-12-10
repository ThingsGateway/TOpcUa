using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 通过地址空间调用方法，核对参数模型、逐项状态和业务返回值。
/// </summary>
public sealed class MethodTests
{
    /// <summary>
    /// 测试方法及其元数据在每个独立地址空间中复用同一组业务身份。
    /// </summary>
    private static readonly UaNodeId MethodId = new(1000, 1);

    /// <summary>
    /// 输入参数属性的业务节点，不与标准 Argument 数据类型编号混淆。
    /// </summary>
    private static readonly UaNodeId InputId = new(1001, 1);

    /// <summary>
    /// 输出参数属性的业务节点。
    /// </summary>
    private static readonly UaNodeId OutputId = new(1002, 1);

    /// <summary>
    /// 直接调用也拒绝非法文本和超配额存储，不能依赖网络解码器替业务入口把关。
    /// </summary>
    [Test]
    public async Task InvalidBinaryFieldsNeverReachTheHandler()
    {
        var calls = 0;
        var space = new UaAddressSpace("urn:methods:fields");
        Install(space, new UaMethod(new[] { Argument("Value", UaNodeIds.BaseDataType, UaValueRanks.Any) },
            Array.Empty<Argument>(), (_, _) =>
            {
                calls++;
                return ValueTask.FromResult(Success());
            }));
        var maximum = UaEncodingLimits.Default.MaxByteStringLength;
        var invalid = new[]
        {
            new UaVariant(UaBuiltInType.String, "invalid\ud800"),
            new UaVariant(UaBuiltInType.String, new string('界', maximum / 3 + 1)),
            new UaVariant(UaBuiltInType.ByteString, new byte[maximum + 1]),
            new UaVariant(UaBuiltInType.Byte, new byte[UaEncodingLimits.Default.MaxArrayLength + 1], true),
            new UaVariant(UaBuiltInType.ExtensionObject, new UaExtensionObject(UaNodeIds.ArgumentEncodingDefaultBinary, 1, new byte[maximum + 1]))
        };
        foreach (var value in invalid)
        {
            var result = await space.CallAsync(Request(value));
            Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidArgument));
            Assert.That(result.InputArgumentResults, Is.EqualTo(new[] { UaStatusCodes.BadTypeMismatch }));
            Assert.That(calls, Is.Zero);
        }

        var legalText = new string('界', maximum / 3) + "a";
        var accepted = await space.CallAsync(Request(new UaVariant(UaBuiltInType.String, legalText)));
        Assert.That(accepted.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(calls, Is.EqualTo(1));
    }

    /// <summary>
    /// 字段校验保留合法空值、空数组及 Unicode，逐个类型通过方法输入和输出两侧的静态分派。
    /// </summary>
    [Test]
    public async Task BinaryFieldValidationPreservesLegalNullEmptyAndUnicodeValues()
    {
        var calls = 0;
        var space = new UaAddressSpace("urn:methods:legal-fields");
        Install(space, new UaMethod(new[] { Argument("Value", UaNodeIds.BaseDataType, UaValueRanks.Any) },
            new[] { Argument("Result", UaNodeIds.BaseDataType, UaValueRanks.Any) }, (context, _) =>
            {
                calls++;
                return ValueTask.FromResult(Success(context.InputArguments.Span[0]));
            }));
        const string text = "合法🙂";
        var values = new[]
        {
            new UaVariant(UaBuiltInType.String, null),
            new UaVariant(UaBuiltInType.String, ""),
            new UaVariant(UaBuiltInType.String, text),
            new UaVariant(UaBuiltInType.String, null, true),
            new UaVariant(UaBuiltInType.String, Array.Empty<string>(), true),
            new UaVariant(UaBuiltInType.String, new[] { null, "", text }, true),
            new UaVariant(UaBuiltInType.XmlElement, new[] { text }, true),
            new UaVariant(UaBuiltInType.ByteString, null),
            new UaVariant(UaBuiltInType.ByteString, Array.Empty<byte>()),
            new UaVariant(UaBuiltInType.ByteString, new byte[]?[] { null, Array.Empty<byte>(), new byte[] { 42 } }, true),
            new UaVariant(UaBuiltInType.NodeId, new[] { new UaNodeId(text, 1), new UaNodeId(new byte[] { 42 }, 1), UaNodeIds.ObjectsFolder }, true),
            new UaVariant(UaBuiltInType.ExpandedNodeId, new[] { new UaExpandedNodeId(new UaNodeId(text, 1), "urn:合法") }, true),
            new UaVariant(UaBuiltInType.QualifiedName, new[] { new UaQualifiedName(1, text) }, true),
            new UaVariant(UaBuiltInType.LocalizedText, new[] { new UaLocalizedText(text, "zh-CN") }, true),
            new UaVariant(UaBuiltInType.ExtensionObject, new[] { new UaExtensionObject(new UaNodeId(text, 1), 1, new byte[] { 42 }) }, true),
            new UaVariant(UaBuiltInType.DiagnosticInfo, new[] { new UaDiagnosticInfo { AdditionalInfo = text } }, true),
            new UaVariant(UaBuiltInType.DataValue, new UaDataValue(new UaVariant(UaBuiltInType.String, text)))
        };
        foreach (var value in values)
        {
            var result = await space.CallAsync(Request(value));
            Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.Good));
            Assert.That(result.OutputArguments, Has.Length.EqualTo(1));
            Assert.That(result.OutputArguments![0], Is.EqualTo(value));
        }

        Assert.That(calls, Is.EqualTo(values.Length));
    }

    /// <summary>
    /// 方法参数节点公开标准属性，外部修改原始声明不影响运行合同，安装失败不残留部分模型。
    /// </summary>
    [Test]
    public async Task MethodModelPublishesArgumentsAndInstallsAtomically()
    {
        var space = new UaAddressSpace("urn:methods:model");
        var input = Argument("Values", UaNodeIds.Int32, UaValueRanks.OneDimension, 4);
        var method = new UaMethod(new[] { input }, new[] { Argument("Text", UaNodeIds.String) },
            static (context, _) => ValueTask.FromResult(Success(new UaVariant(UaBuiltInType.String,
                ((int[])context.InputArguments.Span[0].Value!).Length.ToString(System.Globalization.CultureInfo.InvariantCulture)))));
        input.Name = "Changed";
        input.DataType = UaNodeIds.String;
        input.ValueRank = UaValueRanks.Scalar;
        input.ArrayDimensions![0] = 1;
        Install(space, method);
        var properties = space.Browse(new BrowseDescription
        {
            NodeId = MethodId,
            ReferenceTypeId = UaNodeIds.HasProperty,
            ResultMask = UaBrowseResultMasks.All
        });
        Assert.That(properties.Select(value => value.BrowseName), Is.EqualTo(new[]
        {
            new UaQualifiedName(0, "InputArguments"),
            new UaQualifiedName(0, "OutputArguments")
        }));
        Assert.That(properties.Select(value => value.TypeDefinition.NodeId), Is.All.EqualTo(UaNodeIds.PropertyType));
        Assert.That(space.TryGetNode(InputId, out var inputNode), Is.True);
        Assert.That(inputNode!.Read(UaAttributeIds.DataType).Value!.Value.Value, Is.EqualTo(UaNodeIds.Argument));
        var encoded = (UaExtensionObject[])inputNode.Read(UaAttributeIds.Value).Value!.Value.Value!;
        Assert.That(encoded, Has.Length.EqualTo(1));
        Assert.That(encoded[0].EncodingId, Is.EqualTo(UaNodeIds.ArgumentEncodingDefaultBinary));
        var definition = (Argument)UaMessageEncoding.DecodeExtension(encoded[0])!;
        Assert.That(definition.Name, Is.EqualTo("Values"));
        Assert.That(definition.DataType, Is.EqualTo(UaNodeIds.Int32));
        Assert.That(definition.ValueRank, Is.EqualTo(UaValueRanks.OneDimension));
        Assert.That(definition.ArrayDimensions, Is.EqualTo(new uint[] { 4 }));
        var response = await space.CallAsync(Request(new UaVariant(UaBuiltInType.Int32, new[] { 1, 2, 3, 4 }, true)));
        Assert.That(response.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(response.OutputArguments![0].Value, Is.EqualTo("4"));
        var rejectedMethodId = new UaNodeId(2000, 1);
        var rejectedInputId = new UaNodeId(2001, 1);
        var rejected = new UaNode(rejectedMethodId, NodeClass.Method, new UaQualifiedName(1, "Rejected"),
            new UaLocalizedText("Rejected"), method: method);
        Assert.That(Assert.Throws<UaException>(() => space.AddMethod(UaNodeIds.ObjectsFolder, rejected,
            rejectedInputId, OutputId))!.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdExists));
        Assert.That(space.TryGetNode(rejectedMethodId, out _), Is.False);
        Assert.That(space.TryGetNode(rejectedInputId, out _), Is.False);
        Assert.That(space.Browse(new BrowseDescription
        {
            NodeId = UaNodeIds.ObjectsFolder,
            ReferenceTypeId = UaNodeIds.HasComponent
        }), Has.Length.EqualTo(1));
        Assert.Throws<ArgumentException>(() => space.AddNode(rejected));
    }

    /// <summary>
    /// 无关对象、错误类别与不可执行方法均不进入处理器，状态属性与执行检查保持一致。
    /// </summary>
    [Test]
    public async Task CallsRequireAValidObjectMethodRelationAndExecutableState()
    {
        var space = new UaAddressSpace("urn:methods:relations");
        var calls = 0;
        var method = new UaMethod(null, null, (_, _) =>
        {
            calls++;
            return ValueTask.FromResult(Success());
        });
        Install(space, method);
        var unrelatedId = new UaNodeId(3000, 1);
        space.AddNode(new UaNode(unrelatedId, NodeClass.Object, new UaQualifiedName(1, "Other"), new UaLocalizedText("Other")));
        var missing = await space.CallAsync(new CallMethodRequest
        {
            ObjectId = new UaNodeId(3001, 1),
            MethodId = MethodId
        });
        Assert.That(missing.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdUnknown));
        var unrelated = await space.CallAsync(new CallMethodRequest
        {
            ObjectId = unrelatedId,
            MethodId = MethodId
        });
        Assert.That(unrelated.StatusCode, Is.EqualTo(UaStatusCodes.BadMethodInvalid));
        var wrongClass = await space.CallAsync(new CallMethodRequest
        {
            ObjectId = UaNodeIds.NamespaceArray,
            MethodId = MethodId
        });
        Assert.That(wrongClass.StatusCode, Is.EqualTo(UaStatusCodes.BadNodeIdInvalid));
        var missingMethod = await space.CallAsync(new CallMethodRequest
        {
            ObjectId = UaNodeIds.ObjectsFolder,
            MethodId = unrelatedId
        });
        Assert.That(missingMethod.StatusCode, Is.EqualTo(UaStatusCodes.BadMethodInvalid));
        method.Executable = false;
        Assert.That((await space.CallAsync(Request())).StatusCode, Is.EqualTo(UaStatusCodes.BadNotExecutable));
        Assert.That(space.TryGetNode(MethodId, out var node), Is.True);
        Assert.That(node!.Read(UaAttributeIds.Executable).Value!.Value.Value, Is.False);
        Assert.That(node.Read(UaAttributeIds.UserExecutable).Value!.Value.Value, Is.False);
        method.Executable = true;
        method.UserExecutable = false;
        Assert.That((await space.CallAsync(Request())).StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(calls, Is.Zero);
        method.UserExecutable = true;
        Assert.That((await space.CallAsync(Request())).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(calls, Is.EqualTo(1));
    }

    /// <summary>
    /// 对象实例继承基类型方法，业务仍收到真实对象身份，类型父链禁止循环和多亲。
    /// </summary>
    [Test]
    public async Task InheritedMethodsKeepTheActualObjectIdentity()
    {
        var space = new UaAddressSpace("urn:methods:inheritance");
        var baseId = new UaNodeId(4000, 1);
        var derivedId = new UaNodeId(4001, 1);
        var objectId = new UaNodeId(4002, 1);
        space.AddNode(new UaNode(baseId, NodeClass.ObjectType, new UaQualifiedName(1, "Base"), new UaLocalizedText("Base")));
        space.AddNode(new UaNode(derivedId, NodeClass.ObjectType, new UaQualifiedName(1, "Derived"), new UaLocalizedText("Derived")));
        space.AddNode(new UaNode(objectId, NodeClass.Object, new UaQualifiedName(1, "Instance"), new UaLocalizedText("Instance"),
            typeDefinition: derivedId));
        space.AddReference(baseId, UaNodeIds.HasSubtype, derivedId);
        UaMethodContext observed = default;
        var method = new UaMethod(null, null, (context, _) =>
        {
            observed = context;
            return ValueTask.FromResult(Success());
        });
        Install(space, method, baseId);
        var result = await space.CallAsync(new CallMethodRequest
        {
            ObjectId = objectId,
            MethodId = MethodId
        });
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(observed.ObjectId, Is.EqualTo(objectId));
        Assert.That(observed.MethodId, Is.EqualTo(MethodId));
        Assert.That(Assert.Throws<UaException>(() => space.AddReference(derivedId, UaNodeIds.HasSubtype, baseId))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadReferenceNotAllowed));
        var otherBase = new UaNodeId(4003, 1);
        space.AddNode(new UaNode(otherBase, NodeClass.ObjectType, new UaQualifiedName(1, "OtherBase"), new UaLocalizedText("OtherBase")));
        Assert.Throws<UaException>(() => space.AddReference(otherBase, UaNodeIds.HasSubtype, derivedId));
    }

    /// <summary>
    /// 参数个数、标签与存储、秩、维度上限及矩阵乘积分别拒绝，验证失败不会产生业务副作用。
    /// </summary>
    [Test]
    public async Task InvalidInputsNeverReachTheHandler()
    {
        var space = new UaAddressSpace("urn:methods:validation");
        var calls = 0;
        Install(space, new UaMethod(new[]
        {
            Argument("Count", UaNodeIds.Int32),
            Argument("Values", UaNodeIds.Double, UaValueRanks.ScalarOrOneDimension),
            Argument("Matrix", UaNodeIds.Int32, UaValueRanks.TwoDimensions, 2, 3)
        }, null, (_, _) =>
        {
            calls++;
            return ValueTask.FromResult(Success());
        }));
        var scalar = new UaVariant(UaBuiltInType.Int32, 7);
        var values = new UaVariant(UaBuiltInType.Double, new[] { 1d, 2d }, true);
        var matrix = new UaVariant(UaBuiltInType.Int32, new[] { 1, 2, 3, 4 }, true, new[] { 2, 2 });
        Assert.That((await space.CallAsync(Request(scalar, values))).StatusCode, Is.EqualTo(UaStatusCodes.BadArgumentsMissing));
        Assert.That((await space.CallAsync(Request(scalar, values, matrix, scalar))).StatusCode, Is.EqualTo(UaStatusCodes.BadTooManyArguments));
        var invalidScalars = new[]
        {
            new UaVariant(UaBuiltInType.String, "7"),
            new UaVariant(UaBuiltInType.Int32, 7L),
            new UaVariant(UaBuiltInType.Int32, new[] { 7 }, true),
            default(UaVariant)
        };
        foreach (var invalid in invalidScalars)
        {
            var result = await space.CallAsync(Request(invalid, values, matrix));
            Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidArgument));
            Assert.That(result.InputArgumentResults, Is.EqualTo(new[]
            {
                UaStatusCodes.BadTypeMismatch, UaStatusCodes.Good, UaStatusCodes.Good
            }));
        }

        var rankError = await space.CallAsync(Request(scalar, values with { Dimensions = new[] { 1, 2 } }, matrix));
        Assert.That(rankError.InputArgumentResults, Is.EqualTo(new[]
        {
            UaStatusCodes.Good, UaStatusCodes.BadTypeMismatch, UaStatusCodes.Good
        }));
        foreach (var invalid in new[]
        {
            matrix with { Dimensions = new[] { 2, 3 } },
            matrix with { Value = new[] { 1, 2, 3, 4, 5, 6 }, Dimensions = new[] { 3, 2 } },
            matrix with { Dimensions = new[] { -1, 4 } }
        })
        {
            var result = await space.CallAsync(Request(scalar, values, invalid));
            Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidArgument));
            Assert.That(result.InputArgumentResults, Is.EqualTo(new[]
            {
                UaStatusCodes.Good, UaStatusCodes.Good, UaStatusCodes.BadTypeMismatch
            }));
        }

        Assert.That(calls, Is.Zero);
        Assert.That((await space.CallAsync(Request(scalar, values, matrix))).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That((await space.CallAsync(Request(scalar, new UaVariant(UaBuiltInType.Double, 3d),
            matrix with { Value = new int[6], Dimensions = new[] { 2, 3 } }))).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(calls, Is.EqualTo(2));
    }

    /// <summary>
    /// 抽象数值、枚举和别名沿地址空间父链匹配，扩展对象按编码身份验证，字节串遵守字节数组等价规则。
    /// </summary>
    [Test]
    public async Task ArgumentTypesUseStaticStorageAndAddressSpaceTypeIdentity()
    {
        var space = new UaAddressSpace("urn:methods:types");
        var enumId = new UaNodeId(5000, 1);
        var aliasId = new UaNodeId(5001, 1);
        var structureId = new UaNodeId(5002, 1);
        var encodingId = new UaNodeId(5003, 1);
        foreach (var nodeId in new[] { enumId, aliasId, structureId })
        {
            space.AddNode(new UaNode(nodeId, NodeClass.DataType, new UaQualifiedName(nodeId.NamespaceIndex, nodeId.ToString()),
                new UaLocalizedText("DataType")));
        }

        space.AddNode(new UaNode(encodingId, NodeClass.Object, new UaQualifiedName(0, "Default Binary"), new UaLocalizedText("Default Binary")));
        space.AddReference(UaNodeIds.Enumeration, UaNodeIds.HasSubtype, enumId);
        space.AddReference(UaNodeIds.String, UaNodeIds.HasSubtype, aliasId);
        space.AddReference(UaNodeIds.Structure, UaNodeIds.HasSubtype, structureId);
        space.AddReference(structureId, UaNodeIds.HasEncoding, encodingId);
        var calls = 0;
        Install(space, new UaMethod(new[]
        {
            Argument("Numbers", UaNodeIds.Number, UaValueRanks.OneDimension),
            Argument("Signed", UaNodeIds.Integer),
            Argument("Unsigned", UaNodeIds.UInteger),
            Argument("Enum", enumId),
            Argument("Alias", aliasId),
            Argument("Custom", structureId),
            Argument("Standard", UaNodeIds.Argument),
            Argument("Bytes", UaNodeIds.Byte, UaValueRanks.OneDimension, 3)
        }, null, (_, _) =>
        {
            calls++;
            return ValueTask.FromResult(Success());
        }));
        var input = new[]
        {
            new UaVariant(UaBuiltInType.Variant, new[]
            {
                new UaVariant(UaBuiltInType.Int32, 1),
                new UaVariant(UaBuiltInType.Double, double.NaN)
            }, true),
            new UaVariant(UaBuiltInType.Int64, long.MinValue),
            new UaVariant(UaBuiltInType.UInt64, ulong.MaxValue),
            new UaVariant(UaBuiltInType.Int32, int.MaxValue),
            new UaVariant(UaBuiltInType.String, "sample"),
            new UaVariant(UaBuiltInType.ExtensionObject, new UaExtensionObject(encodingId, 1, Array.Empty<byte>())),
            new UaVariant(UaBuiltInType.ExtensionObject, UaMessageEncoding.EncodeExtension(Argument("X", UaNodeIds.Int32))),
            new UaVariant(UaBuiltInType.ByteString, new byte[] { 1, 2, 3 })
        };
        Assert.That((await space.CallAsync(Request(input))).StatusCode, Is.EqualTo(UaStatusCodes.Good));
        input[1] = new UaVariant(UaBuiltInType.UInt32, 1u);
        input[5] = new UaVariant(UaBuiltInType.ExtensionObject, new UaExtensionObject(UaNodeIds.ArgumentEncodingDefaultBinary, 1, Array.Empty<byte>()));
        input[7] = new UaVariant(UaBuiltInType.ByteString, new byte[] { 1, 2, 3, 4 });
        var rejected = await space.CallAsync(Request(input));
        Assert.That(rejected.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidArgument));
        Assert.That(rejected.InputArgumentResults, Is.EqualTo(new[]
        {
            UaStatusCodes.Good, UaStatusCodes.BadTypeMismatch, UaStatusCodes.Good, UaStatusCodes.Good,
            UaStatusCodes.Good, UaStatusCodes.BadTypeMismatch, UaStatusCodes.Good, UaStatusCodes.BadTypeMismatch
        }));
        Assert.That(calls, Is.EqualTo(1));
        Assert.That(Assert.Throws<UaException>(() => space.AddReference(enumId, UaNodeIds.HasEncoding, encodingId))!.StatusCode,
            Is.EqualTo(UaStatusCodes.BadReferenceNotAllowed));
    }

    /// <summary>
    /// 可选尾参数具备可浏览的描述节点，省略值按空 Variant 补齐且不跳过必需输入检查。
    /// </summary>
    [Test]
    public async Task OptionalTrailingInputsAreBrowsableAndNormalized()
    {
        var space = new UaAddressSpace("urn:methods:optional");
        UaVariant[]? observed = null;
        var method = new UaMethod(new[]
        {
            Argument("Count", UaNodeIds.Int32),
            Argument("Label", UaNodeIds.String),
            Argument("Sequence", UaNodeIds.UInt64)
        }, null, (context, _) =>
        {
            observed = context.InputArguments.ToArray();
            return ValueTask.FromResult(Success());
        }, optionalInputCount: 2);
        var optionalIds = new[] { new UaNodeId(1003, 1), new UaNodeId(1004, 1) };
        Install(space, method, optionalIds: optionalIds);
        var descriptions = space.Browse(new BrowseDescription
        {
            NodeId = MethodId,
            ReferenceTypeId = UaNodeIds.HasOptionalInputArgumentDescription,
            ResultMask = UaBrowseResultMasks.All
        });
        Assert.That(descriptions.Select(value => value.BrowseName.Name), Is.EqualTo(new[] { "Label", "Sequence" }));
        var result = await space.CallAsync(Request(new UaVariant(UaBuiltInType.Int32, 2)));
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(observed, Is.EqualTo(new[] { new UaVariant(UaBuiltInType.Int32, 2), default, default }));
        result = await space.CallAsync(Request(new UaVariant(UaBuiltInType.Int32, 2), new UaVariant(UaBuiltInType.String, string.Empty)));
        Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(observed![1].Value, Is.EqualTo(string.Empty));
        Assert.That(observed[2].Type, Is.EqualTo(UaBuiltInType.Null));
        Assert.That((await space.CallAsync(Request())).StatusCode, Is.EqualTo(UaStatusCodes.BadArgumentsMissing));
    }

    /// <summary>
    /// 错误输出、残缺逐参数结果、应用失败和意外异常各自独立返回，不泄漏伪成功输出。
    /// </summary>
    [Test]
    public async Task HandlerFailuresAndMalformedOutputsRemainPerOperation()
    {
        var space = new UaAddressSpace("urn:methods:results");
        CallMethodResult? supplied = Success();
        Exception? failure = null;
        Install(space, new UaMethod(new[] { Argument("Input", UaNodeIds.Int32) },
            new[] { Argument("Result", UaNodeIds.Int32) }, (_, _) =>
            {
                if (failure != null)
                {
                    return ValueTask.FromException<CallMethodResult>(failure);
                }

                return ValueTask.FromResult(supplied!);
            }));
        var input = new UaVariant(UaBuiltInType.Int32, 1);
        foreach (var invalid in new CallMethodResult?[]
        {
            null,
            Success(),
            Success(new UaVariant(UaBuiltInType.String, "invalid")),
            Success(new UaVariant(UaBuiltInType.Int32, 1L)),
            new CallMethodResult
            {
                InputArgumentResults = new[] { UaStatusCodes.Good, UaStatusCodes.Good },
                OutputArguments = new[] { input }
            },
            new CallMethodResult
            {
                InputArgumentDiagnosticInfos = [new(), new()],
                OutputArguments = new[] { input }
            }
        })
        {
            supplied = invalid;
            var result = await space.CallAsync(Request(input));
            Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.BadUnexpectedError));
            Assert.That(result.OutputArguments, Is.Null.Or.Empty);
        }

        supplied = new CallMethodResult
        {
            StatusCode = UaStatusCodes.BadUserAccessDenied,
            OutputArguments = new[] { input }
        };
        var denied = await space.CallAsync(Request(input));
        Assert.That(denied.StatusCode, Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(denied.OutputArguments, Is.Null.Or.Empty);
        Assert.That(supplied.OutputArguments, Has.Length.EqualTo(1));
        supplied = new CallMethodResult
        {
            InputArgumentResults = new[] { UaStatusCodes.BadTypeMismatch },
            OutputArguments = new[] { input }
        };
        var inputFailure = await space.CallAsync(Request(input));
        Assert.That(inputFailure.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidArgument));
        Assert.That(inputFailure.InputArgumentResults, Is.EqualTo(new[] { UaStatusCodes.BadTypeMismatch }));
        Assert.That(inputFailure.OutputArguments, Is.Null.Or.Empty);
        failure = new UaException(UaStatusCodes.BadNotSupported, "Test application rejection.");
        Assert.That((await space.CallAsync(Request(input))).StatusCode, Is.EqualTo(UaStatusCodes.BadNotSupported));
        failure = new InvalidOperationException("Test callback failure.");
        Assert.That((await space.CallAsync(Request(input))).StatusCode, Is.EqualTo(UaStatusCodes.BadUnexpectedError));
        failure = null;
        supplied = Success(new UaVariant(UaBuiltInType.Int32, 42));
        var recovered = await space.CallAsync(Request(input));
        Assert.That(recovered.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(recovered.OutputArguments![0].Value, Is.EqualTo(42));
    }

    /// <summary>
    /// BaseDataType 的嵌套值仍须可编码，坏输入不进入业务，坏输出及诊断不能逃逸为整批故障。
    /// </summary>
    [Test]
    public async Task NestedValuesAreValidatedBeforeAndAfterTheHandler()
    {
        var space = new UaAddressSpace("urn:methods:nested");
        var calls = 0;
        var output = new UaVariant(UaBuiltInType.Int32, 42);
        UaDiagnosticInfo? diagnostic = null;
        Install(space, new UaMethod(new[] { Argument("Input", UaNodeIds.BaseDataType, UaValueRanks.Any) },
            new[] { Argument("Output", UaNodeIds.BaseDataType, UaValueRanks.Any) }, (_, _) =>
            {
                calls++;
                return ValueTask.FromResult(new CallMethodResult
                {
                    OutputArguments = new[] { output },
                    InputArgumentDiagnosticInfos = diagnostic == null ? null : new[] { diagnostic }
                });
            }));
        var tooDeep = new UaDiagnosticInfo();
        for (var index = 0; index <= UaEncodingLimits.Default.MaxDepth; index++)
        {
            tooDeep = new UaDiagnosticInfo
            {
                InnerDiagnosticInfo = tooDeep
            };
        }

        var cycle = new UaVariant[1];
        cycle[0] = new UaVariant(UaBuiltInType.Variant, cycle, true);
        var invalid = new[]
        {
            new UaVariant(UaBuiltInType.DataValue, new UaDataValue(new UaVariant(UaBuiltInType.Int32, 1L))),
            new UaVariant(UaBuiltInType.DataValue, new[] { new UaDataValue(null, SourcePicoseconds: 1) }, true),
            new UaVariant(UaBuiltInType.ExtensionObject, new UaExtensionObject(UaNodeIds.ArgumentEncodingDefaultBinary, 3)),
            new UaVariant(UaBuiltInType.ExtensionObject, new[] { new UaExtensionObject(default, 1, new byte[] { 1 }) }, true),
            new UaVariant(UaBuiltInType.DiagnosticInfo, tooDeep),
            new UaVariant(UaBuiltInType.DiagnosticInfo, new[] { tooDeep }, true),
            new UaVariant(UaBuiltInType.Variant, cycle, true)
        };
        foreach (var value in invalid)
        {
            var inputFailure = await space.CallAsync(Request(value));
            Assert.That(inputFailure.StatusCode, Is.EqualTo(UaStatusCodes.BadInvalidArgument));
            Assert.That(inputFailure.InputArgumentResults, Is.EqualTo(new[] { UaStatusCodes.BadTypeMismatch }));
        }

        Assert.That(calls, Is.Zero);
        var validInput = new UaVariant(UaBuiltInType.DataValue, new UaDataValue(new UaVariant(UaBuiltInType.Int32, 1)));
        foreach (var value in invalid)
        {
            output = value;
            var result = await space.CallAsync(Request(validInput));
            Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.BadUnexpectedError));
            Assert.That(result.OutputArguments, Is.Null.Or.Empty);
        }

        output = validInput;
        diagnostic = tooDeep;
        Assert.That((await space.CallAsync(Request(validInput))).StatusCode, Is.EqualTo(UaStatusCodes.BadUnexpectedError));
        diagnostic = new UaDiagnosticInfo
        {
            AdditionalInfo = "Valid method diagnostic."
        };
        var recovered = await space.CallAsync(Request(validInput));
        Assert.That(recovered.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        Assert.That(recovered.OutputArguments, Is.EqualTo(new[] { validInput }));
        Assert.That(recovered.InputArgumentDiagnosticInfos![0]!.AdditionalInfo, Is.EqualTo(diagnostic.AdditionalInfo));
        Assert.That(calls, Is.EqualTo(invalid.Length + 2));
    }

    /// <summary>
    /// 取消令牌抵达实际挂起的业务回调，完成后同一方法可再次成功执行。
    /// </summary>
    [Test]
    public async Task CancellationReachesAnAwaitingHandlerAndAllowsTheNextCall()
    {
        var space = new UaAddressSpace("urn:methods:cancel");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Install(space, new UaMethod(null, null, async (_, token) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            return Success();
        }));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var pending = space.CallAsync(Request(), cancelled.Token).AsTask();
        await entered.Task.WaitAsync(timeout.Token);
        cancelled.Cancel();
        var error = await Assert.CatchAsync<OperationCanceledException>(async () => await pending);
        Assert.That(error!.CancellationToken, Is.EqualTo(cancelled.Token));
        release.SetResult();
        Assert.That((await space.CallAsync(Request(), timeout.Token)).StatusCode, Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>
    /// 测试签名使用标准具名类型，维度声明是上限而非实际值的固定尺寸。
    /// </summary>
    private static Argument Argument(string name, UaNodeId dataType, int rank = UaValueRanks.Scalar, params uint[] dimensions)
    {
        return new Argument
        {
            Name = name,
            DataType = dataType,
            ValueRank = rank,
            ArrayDimensions = dimensions
        };
    }

    /// <summary>
    /// 安装真实方法节点及输入输出属性，避免绕过公共模型安装合同。
    /// </summary>
    private static void Install(UaAddressSpace space, UaMethod method, UaNodeId owner = default, UaNodeId[]? optionalIds = null)
    {
        var node = new UaNode(MethodId, NodeClass.Method, new UaQualifiedName(1, "Invoke"),
            new UaLocalizedText("Invoke"), method: method);
        space.AddMethod(owner.IsNull ? UaNodeIds.ObjectsFolder : owner, node, InputId, OutputId, optionalIds);
    }

    /// <summary>
    /// 构造对象与方法身份明确的调用，不给输入额外增加序列化或类型转换。
    /// </summary>
    private static CallMethodRequest Request(params UaVariant[] inputs)
    {
        return new CallMethodRequest
        {
            ObjectId = UaNodeIds.ObjectsFolder,
            MethodId = MethodId,
            InputArguments = inputs
        };
    }

    /// <summary>
    /// 业务输出直接交给协议层检查，不由测试辅助函数预先校验或修正。
    /// </summary>
    private static CallMethodResult Success(params UaVariant[] outputs)
    {
        return new CallMethodResult
        {
            OutputArguments = outputs
        };
    }
}
