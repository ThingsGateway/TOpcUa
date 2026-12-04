using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TGateway.OpcUa.Models;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 核对模型 URI、版本及类型和编码索引的原子替换，旧计划不能跨代混合依赖。
/// </summary>
public sealed class ComplexModelLifecycleTests
{
    /// <summary>
    /// 三个独立 URI 组成可逐层替换的具体字段依赖链。
    /// </summary>
    private const string LeafUri = "urn:test:model-lifecycle:leaf";

    /// <summary>
    /// 中间模型与叶模型使用不同会话索引。
    /// </summary>
    private const string ParentUri = "urn:test:model-lifecycle:parent";

    /// <summary>
    /// 最外层用于检验传递依赖也必须重建。
    /// </summary>
    private const string RootUri = "urn:test:model-lifecycle:root";

    /// <summary>
    /// 未受模型替换影响的匿名定义保留其现有所有权和描述器。
    /// </summary>
    private const string OtherUri = "urn:test:model-lifecycle:other";

    /// <summary>
    /// 跨 URI 模型无须拓扑排序即可整批安装，失败或替换均不改变已经取得的目录。
    /// </summary>
    [Test]
    public void InstallAndReplacePublishCompleteVersionedGraphs()
    {
        var registry = new UaComplexTypeRegistry();
        var leaf = CreateType(LeafUri, 2, "Leaf", UaNodeIds.Int32);
        var parent = CreateType(ParentUri, 3, "Parent", leaf.DataTypeId);
        var definitions = new[] { leaf };
        var model = new UaComplexTypeModel(LeafUri, "1", definitions);
        definitions[0] = CreateType(LeafUri, 2, "Mutated", UaNodeIds.Int64);
        registry.InstallModels(new[] { new UaComplexTypeModel(ParentUri, "1", new[] { parent }), model });
        var snapshot = registry.GetModels();
        Assert.That(model.Descriptors[0], Is.SameAs(leaf));
        var value = new UaStructureValue(parent) { [0] = new UaStructureValue(leaf) { [0] = -42 } };
        var previous = registry.Encode(value);
        Assert.That(previous.Body, Is.EqualTo(Convert.FromHexString("D6FFFFFF")));
        Assert.That(((UaStructureValue)registry.Decode(previous)![0]!)[0], Is.EqualTo(-42));

        var nextLeaf = CreateType(LeafUri, 2, "Leaf", UaNodeIds.Int64);
        var nextParent = CreateType(ParentUri, 3, "Parent", nextLeaf.DataTypeId);
        registry.InstallModels(new[]
        {
            new UaComplexTypeModel(LeafUri, "2", new[] { nextLeaf }),
            new UaComplexTypeModel(ParentUri, "2", new[] { nextParent })
        });
        Assert.That(snapshot.Select(item => item.Version), Is.All.EqualTo("1"));
        Assert.That(registry.GetModels().Select(item => item.Version), Is.All.EqualTo("2"));
        Assert.That(registry.TryGet(leaf.DataTypeId, out var current), Is.True);
        Assert.That(current, Is.SameAs(nextLeaf));
        Assert.That(Assert.Throws<UaException>(() => registry.Encode(value))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(Assert.Throws<UaException>(() => registry.DeepClone(value))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        Assert.That(Assert.Throws<UaException>(() => registry.ContentEquals(value, value))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTypeMismatch));
        var nextValue = new UaStructureValue(nextParent) { [0] = new UaStructureValue(nextLeaf) { [0] = long.MinValue } };
        var encoded = registry.Encode(nextValue);
        Assert.That(encoded.Body, Is.EqualTo(Convert.FromHexString("0000000000000080")));
        Assert.That(((UaStructureValue)registry.Decode(encoded)![0]!)[0], Is.EqualTo(long.MinValue));
    }

    /// <summary>
    /// 直接和传递消费者都需要新计划；只更新版本或复用旧描述器不能绕过依赖闭包。
    /// </summary>
    [Test]
    public void ChangedDependenciesRequireEveryRetainedConsumerToBeRebuilt()
    {
        var registry = new UaComplexTypeRegistry();
        var leaf = CreateType(LeafUri, 2, "Leaf", UaNodeIds.Int32);
        var parent = CreateType(ParentUri, 3, "Parent", leaf.DataTypeId);
        var root = CreateType(RootUri, 4, "Root", parent.DataTypeId);
        registry.InstallModels(new[]
        {
            new UaComplexTypeModel(LeafUri, "1", new[] { leaf }),
            new UaComplexTypeModel(ParentUri, "1", new[] { parent }),
            new UaComplexTypeModel(RootUri, "1", new[] { root })
        });
        var nextLeaf = CreateType(LeafUri, 2, "Leaf", UaNodeIds.Int64);
        var nextParent = CreateType(ParentUri, 3, "Parent", nextLeaf.DataTypeId);
        var leafModel = new UaComplexTypeModel(LeafUri, "2", new[] { nextLeaf });
        Assert.Throws<InvalidOperationException>(() => registry.InstallModels(new[] { leafModel }));
        Assert.Throws<InvalidOperationException>(() => registry.InstallModels(new[]
        {
            leafModel, new UaComplexTypeModel(ParentUri, "2", new[] { parent }),
            new UaComplexTypeModel(RootUri, "2", new[] { root })
        }));
        var parentModel = new UaComplexTypeModel(ParentUri, "2", new[] { nextParent });
        Assert.Throws<InvalidOperationException>(() => registry.InstallModels(new[] { leafModel, parentModel }));
        Assert.That(registry.GetModels().Select(model => model.Version), Is.All.EqualTo("1"));
        registry.InstallModels(new[]
        {
            leafModel, parentModel,
            new UaComplexTypeModel(RootUri, "2", new[] { CreateType(RootUri, 4, "Root", nextParent.DataTypeId) })
        });
        Assert.That(registry.GetModels().Select(model => model.Version), Is.All.EqualTo("2"));
        Assert.That(registry.TryGet(leaf.DataTypeId, out var actual), Is.True);
        Assert.That(actual, Is.SameAs(nextLeaf));
    }

    /// <summary>
    /// 匿名注册与命名模型共用依赖规则，不能被替换偷取；全部清空后才可重新声明其所有权。
    /// </summary>
    [Test]
    public void AnonymousRegistrationsKeepOwnershipAndParticipateInDependencies()
    {
        var registry = new UaComplexTypeRegistry();
        var leaf = CreateType(LeafUri, 2, "Leaf", UaNodeIds.Int32);
        registry.InstallModels(new[] { new UaComplexTypeModel(LeafUri, "1", new[] { leaf }) });
        var anonymous = CreateType(ParentUri, 3, "Anonymous", leaf.DataTypeId);
        registry.Register(new[] { anonymous });
        var next = CreateType(LeafUri, 2, "Leaf", UaNodeIds.Int64);
        Assert.Throws<InvalidOperationException>(() => registry.InstallModels(new[] { new UaComplexTypeModel(LeafUri, "2", new[] { next }) }));
        Assert.Throws<ArgumentException>(() => registry.RemoveModels(new[] { LeafUri }));
        Assert.Throws<ArgumentException>(() => registry.InstallModels(new[] { new UaComplexTypeModel(ParentUri, "1", new[] { anonymous }) }));
        Assert.That(registry.TryGet(anonymous.DataTypeId, out var actual), Is.True);
        Assert.That(actual, Is.SameAs(anonymous));
        registry.Clear();
        Assert.That(registry.GetModels(), Is.Empty);
        Assert.That(registry.GetDescriptors(), Is.Empty);
        registry.InstallModels(new[]
        {
            new UaComplexTypeModel(ParentUri, "1", new[] { anonymous }), new UaComplexTypeModel(LeafUri, "2", new[] { next })
        });
        Assert.That(registry.GetModels(), Has.Count.EqualTo(2));
    }

    /// <summary>
    /// 批量移除不能留下悬空字段，完整移除后两个反向索引释放身份，未涉及的值继续可用。
    /// </summary>
    [Test]
    public void RemovalChecksDependenciesAndReleasesBothIdentityIndexes()
    {
        var registry = new UaComplexTypeRegistry();
        var leaf = CreateType(LeafUri, 2, "Leaf", UaNodeIds.Int32);
        var parent = CreateType(ParentUri, 3, "Parent", leaf.DataTypeId);
        var other = CreateType(OtherUri, 4, "Other", UaNodeIds.UInt64);
        registry.Register(new[] { other });
        registry.InstallModels(new[]
        {
            new UaComplexTypeModel(LeafUri, "1", new[] { leaf }), new UaComplexTypeModel(ParentUri, "1", new[] { parent })
        });
        var oldValue = new UaStructureValue(leaf) { [0] = -1 };
        var oldBody = registry.Encode(oldValue);
        var otherValue = new UaStructureValue(other) { [0] = ulong.MaxValue };
        Assert.Throws<ArgumentException>(() => registry.RemoveModels(new[] { LeafUri }));
        Assert.Throws<KeyNotFoundException>(() => registry.RemoveModels(new[] { ParentUri, "urn:missing" }));
        Assert.That(registry.GetModels(), Has.Count.EqualTo(2));
        Assert.That(registry.Decode(oldBody)![0], Is.EqualTo(-1));
        registry.RemoveModels(new[] { LeafUri, ParentUri });
        Assert.That(registry.GetModels(), Is.Empty);
        Assert.That(registry.GetDescriptors(), Is.EqualTo(new[] { other }));
        Assert.That(registry.Decode(oldBody), Is.Null);
        Assert.That(registry.TryGet(leaf.DataTypeId, out _), Is.False);
        Assert.That(registry.TryGet(parent.DataTypeId, out _), Is.False);
        Assert.That(registry.Encode(otherValue).Body, Is.EqualTo(Convert.FromHexString("FFFFFFFFFFFFFFFF")));
        var reused = CreateType(LeafUri, 2, "Leaf", UaNodeIds.UInt32);
        registry.Register(new[] { reused });
        Assert.That(registry.Decode(oldBody)!.Descriptor, Is.SameAs(reused));
        Assert.That(registry.Decode(oldBody)![0], Is.EqualTo(uint.MaxValue));
    }

    /// <summary>
    /// 失败出现在批次尾部也不能泄漏首个新模型、类型、编码或版本。
    /// </summary>
    [TestCase("MissingDependency", TestName = "ModelInstall_MissingDependency")]
    [TestCase("EncodingCollision", TestName = "ModelInstall_EncodingCollision")]
    [TestCase("TypeEncodingCollision", TestName = "ModelInstall_TypeEncodingCollision")]
    [TestCase("MissingEncoding", TestName = "ModelInstall_MissingEncoding")]
    [TestCase("NamespaceCollision", TestName = "ModelInstall_NamespaceCollision")]
    [TestCase("DuplicateModel", TestName = "ModelInstall_DuplicateModel")]
    [TestCase("Capacity", TestName = "ModelInstall_Capacity")]
    public void InvalidBatchesNeverPublishPartialModels(string scenario)
    {
        var registry = new UaComplexTypeRegistry(scenario == "Capacity" ? 2 : 100);
        var original = CreateType(LeafUri, 2, "Leaf", UaNodeIds.Int32);
        registry.InstallModels(new[] { new UaComplexTypeModel(LeafUri, "1", new[] { original }) });
        var valid = CreateType(ParentUri, 3, "Valid", UaNodeIds.Int64);
        var invalid = scenario switch
        {
            "MissingDependency" => CreateType(RootUri, 4, "Invalid", new UaNodeId("Unregistered", 4)),
            "EncodingCollision" => new UaTypeDescriptor(new UaNodeId("Invalid", 4), original.BinaryEncodingId, "Invalid", UaTypeKind.Structure, namespaceUri: RootUri),
            "TypeEncodingCollision" => new UaTypeDescriptor(original.BinaryEncodingId, new UaNodeId("InvalidBinary", 2), "Invalid", UaTypeKind.Structure, namespaceUri: RootUri),
            "MissingEncoding" => new UaTypeDescriptor(new UaNodeId("Invalid", 4), default, "Invalid", UaTypeKind.Structure, namespaceUri: RootUri),
            "NamespaceCollision" => CreateType(RootUri, 3, "Invalid", UaNodeIds.Int32),
            _ => CreateType(RootUri, 4, "Invalid", UaNodeIds.Int32)
        };
        var batch = new[]
        {
            new UaComplexTypeModel(ParentUri, "1", new[] { valid }),
            new UaComplexTypeModel(scenario == "DuplicateModel" ? ParentUri : RootUri, "2", new[]
            {
                scenario == "DuplicateModel" ? CreateType(ParentUri, 3, "Duplicate", UaNodeIds.Int32) : invalid
            })
        };
        if (scenario == "Capacity")
        {
            Assert.That(Assert.Throws<UaException>(() => registry.InstallModels(batch))!.StatusCode, Is.EqualTo(UaStatusCodes.BadOutOfMemory));
        }
        else
        {
            Assert.Throws<ArgumentException>(() => registry.InstallModels(batch));
        }
        Assert.That(registry.GetModels(), Has.Count.EqualTo(1));
        Assert.That(registry.GetModels()[0].Version, Is.EqualTo("1"));
        Assert.That(registry.GetDescriptors(), Is.EqualTo(new[] { original }));
        Assert.That(registry.TryGet(valid.DataTypeId, out _), Is.False);
        Assert.That(registry.Decode(new UaExtensionObject(valid.BinaryEncodingId, (byte)UaExtensionObjectEncodings.Binary, new byte[8])), Is.Null);
        Assert.That(registry.Encode(new UaStructureValue(original) { [0] = 42 }).Body, Is.EqualTo(Convert.FromHexString("2A000000")));
    }

    /// <summary>
    /// 调用方枚举器抛错、重复移除或空批次不会改变现有模型及其可编码值。
    /// </summary>
    [Test]
    public void InputFailuresAndEmptyBatchesPreserveThePublishedCatalog()
    {
        var registry = new UaComplexTypeRegistry();
        var descriptor = CreateType(LeafUri, 2, "Leaf", UaNodeIds.Int32);
        var model = new UaComplexTypeModel(LeafUri, "1", new[] { descriptor });
        registry.InstallModels(new[] { model });
        Assert.Throws<InvalidOperationException>(() => registry.InstallModels(FailedModels(model)));
        Assert.Throws<InvalidOperationException>(() => registry.RemoveModels(FailedUris(LeafUri)));
        Assert.Throws<ArgumentException>(() => registry.RemoveModels(new[] { LeafUri, LeafUri }));
        registry.InstallModels(Array.Empty<UaComplexTypeModel>());
        registry.RemoveModels(Array.Empty<string>());
        Assert.That(registry.GetModels(), Is.EqualTo(new[] { model }));
        Assert.That(registry.Encode(new UaStructureValue(descriptor) { [0] = 7 }).Body, Is.EqualTo(Convert.FromHexString("07000000")));
        registry.InstallModels(new[] { new UaComplexTypeModel(LeafUri, "metadata-only", new[] { descriptor }) });
        Assert.That(registry.GetModels()[0].Version, Is.EqualTo("metadata-only"));
        Assert.That(registry.Encode(new UaStructureValue(descriptor) { [0] = 8 }).Body, Is.EqualTo(Convert.FromHexString("08000000")));
    }

    /// <summary>
    /// 替换先释放原模型预算；超额替换保留原代次，恰好达到容量的后继仍能安装。
    /// </summary>
    [Test]
    public void ReplacementReusesCapacityWithoutLeakingFailedVersions()
    {
        var registry = new UaComplexTypeRegistry(2);
        var original = CreateType(LeafUri, 2, "Leaf", UaNodeIds.Int32);
        registry.InstallModels(new[] { new UaComplexTypeModel(LeafUri, "1", new[] { original }) });
        var first = CreateType(LeafUri, 2, "Leaf", UaNodeIds.Int64);
        var second = CreateType(LeafUri, 2, "Second", UaNodeIds.Int64);
        var third = CreateType(LeafUri, 2, "Third", UaNodeIds.Int64);
        Assert.That(Assert.Throws<UaException>(() => registry.InstallModels(new[]
        {
            new UaComplexTypeModel(LeafUri, "oversized", new[] { first, second, third })
        }))!.StatusCode, Is.EqualTo(UaStatusCodes.BadOutOfMemory));
        Assert.That(registry.GetModels()[0].Version, Is.EqualTo("1"));
        Assert.That(registry.TryGet(original.DataTypeId, out var previous), Is.True);
        Assert.That(previous, Is.SameAs(original));
        registry.InstallModels(new[] { new UaComplexTypeModel(LeafUri, "2", new[] { first, second }) });
        Assert.That(registry.GetDescriptors(), Has.Count.EqualTo(2));
        Assert.That(registry.GetModels()[0].Version, Is.EqualTo("2"));
        registry.InstallModels(new[] { new UaComplexTypeModel(LeafUri, "3", new[] { third }) });
        Assert.That(registry.TryGet(first.DataTypeId, out _), Is.False);
        Assert.That(registry.TryGet(second.DataTypeId, out _), Is.False);
        Assert.That(registry.Decode(new UaExtensionObject(first.BinaryEncodingId, (byte)UaExtensionObjectEncodings.Binary, new byte[8])), Is.Null);
        Assert.That(registry.GetDescriptors(), Is.EqualTo(new[] { third }));
    }

    /// <summary>
    /// 模型安装后的匿名扩展也不得制造 URI 索引冲突或复用数据类型的编码身份。
    /// </summary>
    [Test]
    public void AnonymousExtensionsCannotBreakInstalledModelBindings()
    {
        var registry = new UaComplexTypeRegistry();
        var original = CreateType(LeafUri, 2, "Leaf", UaNodeIds.Int32);
        registry.InstallModels(new[] { new UaComplexTypeModel(LeafUri, "1", new[] { original }) });
        Assert.Throws<ArgumentException>(() => registry.Register(new[] { CreateType(LeafUri, 3, "WrongIndex", UaNodeIds.Int32) }));
        Assert.Throws<ArgumentException>(() => registry.Register(new[] { CreateType(OtherUri, 2, "WrongUri", UaNodeIds.Int32) }));
        var collision = new UaTypeDescriptor(new UaNodeId("Other", 3), original.DataTypeId, "Other", UaTypeKind.Structure, namespaceUri: OtherUri);
        Assert.Throws<ArgumentException>(() => registry.Register(new[] { collision }));
        Assert.That(registry.GetDescriptors(), Is.EqualTo(new[] { original }));
        registry.Register(new[] { CreateType(OtherUri, 3, "Other", UaNodeIds.Int64) });
        Assert.That(registry.GetDescriptors(), Has.Count.EqualTo(2));
        registry.RemoveModels(new[] { LeafUri });
        Assert.That(registry.GetModels(), Is.Empty);
        Assert.That(registry.GetDescriptors().Single().Name, Is.EqualTo("Other"));
    }

    /// <summary>
    /// 同一 URI 重新绑定会话索引时整批替换，旧编码身份随旧类型一同退出，新一代不沿用原索引。
    /// </summary>
    [Test]
    public void GeneratedBindingsCanReplaceAndRebindCompleteUriGraphs()
    {
        var namespaces = new[] { UaBinarySchema.UaNamespaceUri, CSharpSchema.NamespaceUri, CSharpSchema.ExternalUri };
        var generated = new CSharpModel(namespaces);
        var external = new CSharpExternalModel(namespaces);
        var registry = new UaComplexTypeRegistry();
        registry.InstallModels(new[]
        {
            new UaComplexTypeModel(CSharpSchema.NamespaceUri, "1", generated.Descriptors),
            new UaComplexTypeModel(CSharpSchema.ExternalUri, "1", external.Descriptors)
        });
        var value = new CSharpModel.ChoiceValue { Selection = CSharpModel.ChoiceSelection.Numbers, Numbers = new[] { long.MinValue } };
        var original = generated.EncodeChoice(value);
        Assert.That(registry.Decode(original)!["Numbers"], Is.EqualTo(new[] { long.MinValue }));
        var reboundNamespaces = new[] { UaBinarySchema.UaNamespaceUri, OtherUri, CSharpSchema.ExternalUri, CSharpSchema.NamespaceUri };
        var rebound = new CSharpModel(reboundNamespaces);
        var reboundExternal = new CSharpExternalModel(reboundNamespaces);
        registry.InstallModels(new[]
        {
            new UaComplexTypeModel(CSharpSchema.NamespaceUri, "2", rebound.Descriptors),
            new UaComplexTypeModel(CSharpSchema.ExternalUri, "2", reboundExternal.Descriptors)
        });
        Assert.That(registry.Decode(original), Is.Null);
        var extension = rebound.EncodeChoice(value);
        Assert.That(extension.EncodingId.NamespaceIndex, Is.EqualTo(3));
        var decoded = registry.Decode(extension)!;
        Assert.That(decoded["Numbers"], Is.EqualTo(new[] { long.MinValue }));
        Assert.That(registry.Encode(decoded).Body, Is.EqualTo(original.Body));
        registry.RemoveModels(new[] { CSharpSchema.NamespaceUri, CSharpSchema.ExternalUri });
        Assert.That(registry.GetModels(), Is.Empty);
        Assert.That(registry.Decode(extension), Is.Null);
    }

    /// <summary>
    /// 递归字段可由单批发布，自引用不成为移除阻塞；有界可选布局仍按黄金正文编码。
    /// </summary>
    [Test]
    public void RecursiveModelsCanBeReplacedAndRemovedWithoutDanglingIndexes()
    {
        var id = new UaNodeId("Recursive", 2);
        var descriptor = new UaTypeDescriptor(id, new UaNodeId("Recursive.Binary", 2), "Recursive", UaTypeKind.OptionalStructure,
            new[] { new UaFieldDescriptor("Next", id, IsOptional: true) }, namespaceUri: LeafUri);
        var registry = new UaComplexTypeRegistry();
        registry.InstallModels(new[] { new UaComplexTypeModel(LeafUri, "1", new[] { descriptor }) });
        var value = new UaStructureValue(descriptor) { [0] = new UaStructureValue(descriptor) };
        Assert.That(registry.Encode(value).Body, Is.EqualTo(Convert.FromHexString("0100000000000000")));
        registry.RemoveModels(new[] { LeafUri });
        Assert.That(registry.TryGet(id, out _), Is.False);
        registry.InstallModels(new[] { new UaComplexTypeModel(LeafUri, "2", new[] { descriptor }) });
        Assert.That(registry.Encode(value).Body, Is.EqualTo(Convert.FromHexString("0100000000000000")));
    }

    /// <summary>
    /// 并发替换只允许看到完整 signed 或 unsigned 图，不能在一个正文中混入两代子类型。
    /// </summary>
    [Test]
    public async Task ConcurrentReplacementKeepsEveryDecodeOnOneCompleteSnapshot()
    {
        var signed = CreateType(LeafUri, 2, "Leaf", UaNodeIds.Int32);
        var unsigned = CreateType(LeafUri, 2, "Leaf", UaNodeIds.UInt32);
        var signedParent = new UaTypeDescriptor(new UaNodeId("Parent", 3), new UaNodeId("Parent.Binary", 3), "Parent", UaTypeKind.Structure,
            new[] { new UaFieldDescriptor("First", signed.DataTypeId), new UaFieldDescriptor("Second", signed.DataTypeId) }, namespaceUri: ParentUri);
        var unsignedParent = new UaTypeDescriptor(signedParent.DataTypeId, signedParent.BinaryEncodingId, "Parent", UaTypeKind.Structure,
            signedParent.Fields, namespaceUri: ParentUri);
        var signedModels = new[]
        {
            new UaComplexTypeModel(LeafUri, "signed", new[] { signed }), new UaComplexTypeModel(ParentUri, "signed", new[] { signedParent })
        };
        var unsignedModels = new[]
        {
            new UaComplexTypeModel(LeafUri, "unsigned", new[] { unsigned }), new UaComplexTypeModel(ParentUri, "unsigned", new[] { unsignedParent })
        };
        var registry = new UaComplexTypeRegistry();
        registry.InstallModels(signedModels);
        var body = new UaExtensionObject(signedParent.BinaryEncodingId, (byte)UaExtensionObjectEncodings.Binary,
            Convert.FromHexString("FFFFFFFFFEFFFFFF"));
        using var start = new ManualResetEventSlim();
        var writer = Task.Run(() =>
        {
            start.Wait();
            for (var index = 0; index < 200; index++)
            {
                registry.InstallModels(index % 2 == 0 ? unsignedModels : signedModels);
            }
        });
        var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            start.Wait();
            for (var index = 0; index < 1000; index++)
            {
                var decoded = registry.Decode(body)!;
                var first = (UaStructureValue)decoded[0]!;
                var second = (UaStructureValue)decoded[1]!;
                if (ReferenceEquals(decoded.Descriptor, signedParent))
                {
                    Assert.That(first.Descriptor, Is.SameAs(signed));
                    Assert.That(first[0], Is.TypeOf<int>().And.EqualTo(-1));
                    Assert.That(second.Descriptor, Is.SameAs(signed));
                    Assert.That(second[0], Is.TypeOf<int>().And.EqualTo(-2));
                }
                else
                {
                    Assert.That(decoded.Descriptor, Is.SameAs(unsignedParent));
                    Assert.That(first.Descriptor, Is.SameAs(unsigned));
                    Assert.That(first[0], Is.TypeOf<uint>().And.EqualTo(uint.MaxValue));
                    Assert.That(second.Descriptor, Is.SameAs(unsigned));
                    Assert.That(second[0], Is.TypeOf<uint>().And.EqualTo(uint.MaxValue - 1));
                }
            }
        })).ToArray();
        start.Set();
        await Task.WhenAll(readers.Append(writer)).WaitAsync(TimeSpan.FromSeconds(30));
    }

    /// <summary>
    /// 非法归属不能通过一个只读集合包装变成可安装模型。
    /// </summary>
    [TestCase("Empty", TestName = "ModelDefinition_Empty")]
    [TestCase("WrongUri", TestName = "ModelDefinition_WrongUri")]
    [TestCase("DifferentIndexes", TestName = "ModelDefinition_DifferentIndexes")]
    [TestCase("Duplicate", TestName = "ModelDefinition_Duplicate")]
    [TestCase("StandardNamespace", TestName = "ModelDefinition_StandardNamespace")]
    public void InvalidModelDefinitionsFailBeforeRegistration(string scenario)
    {
        var descriptor = CreateType(LeafUri, 2, "Leaf", UaNodeIds.Int32);
        var definitions = scenario switch
        {
            "Empty" => Array.Empty<UaTypeDescriptor>(),
            "WrongUri" => new[] { CreateType(OtherUri, 2, "Other", UaNodeIds.Int32) },
            "DifferentIndexes" => new[] { descriptor, CreateType(LeafUri, 3, "Other", UaNodeIds.Int32) },
            "Duplicate" => new[] { descriptor, descriptor },
            _ => new[] { descriptor }
        };
        Assert.Throws<ArgumentException>(() => new UaComplexTypeModel(scenario == "StandardNamespace" ? UaBinarySchema.UaNamespaceUri : LeafUri, "1", definitions));
    }

    /// <summary>
    /// 构造使用字符串协议身份的单字段结构，避免把业务测试编号误作标准节点常量。
    /// </summary>
    private static UaTypeDescriptor CreateType(string uri, ushort index, string name, UaNodeId fieldType)
    {
        return new UaTypeDescriptor(new UaNodeId(name, index), new UaNodeId(name + ".Binary", index), name, UaTypeKind.Structure,
            new[] { new UaFieldDescriptor("Value", fieldType) }, namespaceUri: uri);
    }

    /// <summary>
    /// 首个模型已经产出后模拟调用方枚举失败，注册表不得提前发布它。
    /// </summary>
    private static IEnumerable<UaComplexTypeModel> FailedModels(UaComplexTypeModel model)
    {
        yield return model;
        throw new InvalidOperationException("The model source failed.");
    }

    /// <summary>
    /// 首个移除身份已经产出后模拟来源失败，不得先移除已有模型。
    /// </summary>
    private static IEnumerable<string> FailedUris(string uri)
    {
        yield return uri;
        throw new InvalidOperationException("The model URI source failed.");
    }
}
