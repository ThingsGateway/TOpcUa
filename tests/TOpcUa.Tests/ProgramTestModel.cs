using System;
using System.Linq;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>程序测试使用真实注册类型、方法服务和可浏览结果，测试辅助不修改引擎内部状态。</summary>
internal static class ProgramTestModel
{
    /// <summary>结果字段有明确的业务限定名，避免测试把标准零命名空间字段与业务字段混用。</summary>
    internal static readonly UaQualifiedName ResultName = new(1, "Output");

    /// <summary>定义带一个UInt32最终结果的程序类型，容量参数覆盖类型与实例生命周期边界。</summary>
    internal static UaNodeId Define(UaServer server, string prefix = "program", uint maxInstances = UaProgramTypeOptions.Unlimited,
        uint maxRecycles = UaProgramTypeOptions.Unlimited, bool creatable = false, bool array = false, UaProgramOptions? defaults = null)
    {
        var typeId = new UaNodeId(prefix + "/Type", 1);
        server.Programs.DefineType(new UaProgramTypeOptions
        {
            NodeId = typeId,
            Name = prefix + "Type",
            MaximumInstances = maxInstances,
            MaximumRecycleCount = maxRecycles,
            Creatable = creatable,
            InstanceDefaults = defaults,
            FinalResultFields = new[] { new Argument { Name = ResultName.Name, DataType = UaNodeIds.UInt32,
                ValueRank = array ? UaValueRanks.OneDimension : UaValueRanks.Scalar, ArrayDimensions = array ? new uint[] { 2 } : null } }
        });
        return typeId;
    }

    /// <summary>经标准方法声明身份调用，让地址空间实际解析实例覆盖并执行固定签名验证。</summary>
    internal static ValueTask<CallMethodResult> Call(UaServer server, UaProgram program, UaNodeId method, UaVariant[]? arguments = null)
        => server.AddressSpace.CallAsync(new CallMethodRequest { ObjectId = program.NodeId, MethodId = method, InputArguments = arguments });

    /// <summary>标准字段逐段沿真实引用解析，找不到或歧义均由断言暴露。</summary>
    internal static UaNode Resolve(UaServer server, UaNodeId owner, params UaQualifiedName[] names)
    {
        foreach (var name in names)
        {
            var matches = server.AddressSpace.Browse(new BrowseDescription
            {
                NodeId = owner,
                BrowseDirection = BrowseDirection.Forward,
                ReferenceTypeId = UaNodeIds.Aggregates,
                IncludeSubtypes = true,
                ResultMask = UaBrowseResultMasks.All
            })
                .Where(reference => reference.BrowseName == name).ToArray();
            Assert.That(matches, Has.Length.EqualTo(1), name.ToString());
            owner = matches.Single().NodeId.NodeId;
        }
        Assert.That(server.AddressSpace.TryGetNode(owner, out var node), Is.True);
        return node!;
    }

    /// <summary>普通标准字段读取仍走节点动态读合同，不读取内部程序附加数据。</summary>
    internal static UaDataValue Read(UaServer server, UaProgram program, params string[] path)
        => Resolve(server, program.NodeId, path.Select(name => new UaQualifiedName(0, name)).ToArray()).Read(UaAttributeIds.Value);

    /// <summary>业务结果准备器仅在进入终态时产生完整结果，其余转换提供可监控的中间值。</summary>
    internal static UaProgramTransitionResult Results(UaProgramTransitionContext context) => new()
    {
        IntermediateResult = UaVariant.FromUInt32(37),
        FinalResults = context.TargetStateId == UaNodeIds.ProgramStateMachineTypeHalted ? new[] { UaVariant.FromUInt32(73) } : null
    };

    /// <summary>统一断言明确标准错误码，避免只检查异常类型掩盖错误的业务拒绝路径。</summary>
    internal static void Reject(Action action, uint status) => Assert.That(Assert.Throws<UaException>(() => action())!.StatusCode, Is.EqualTo(status));
}
