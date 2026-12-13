using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.QuickStart;

/// <summary>父设备与加工子机的独立TCP例子，标准字段来自源生成目录，业务状态图逐项定义。</summary>
internal static class SampleHierarchicalStateMachines
{
    /// <summary>示例业务编号与数组顺序无关，真实属性和断言共用明确名称。</summary>
    private const uint IdleNumber = 11, ActiveNumber = 23, StartNumber = 101, FinishNumber = 203;
    /// <summary>子机声明的命名空间属于业务模型，标准动态字段仍使用命名空间零。</summary>
    private static readonly UaQualifiedName CycleName = new(1, "Cycle");

    /// <summary>客户端先启动父机再调用子机方法，跨层Finish回到父初态后读取子机BadStateNotActive。</summary>
    internal static async Task RunAsync(string endpoint, CancellationToken cancellationToken)
    {
        await using var server = new UaServer("urn:example:hierarchical-state-machines");
        var nodes = new List<UaNode>(); var references = new List<UaModelReference>();
        var parent = Define(nodes, references, "Equipment");
        var child = Define(nodes, references, "Cycle");
        var childDeclaration = Id("Equipment/Cycle"); var finish = Id("Equipment/Finish"); var finishMethod = Id("Equipment/FinishMethod");
        nodes.Add(new(childDeclaration, NodeClass.Object, CycleName, new("Cycle"), typeDefinition: child.Type));
        nodes.Add(new(finish, NodeClass.Object, new(1, "CycleToIdle"), new("Cycle to idle"), typeDefinition: UaNodeIds.TransitionType));
        nodes.Add(new(finishMethod, NodeClass.Method, new(1, "Finish"), new("Finish")));
        references.Add(new(parent.Type, UaNodeIds.HasComponent, childDeclaration));
        references.Add(new(parent.Active, UaNodeIds.HasSubStateMachine, childDeclaration));
        references.Add(new(parent.Type, UaNodeIds.HasComponent, finish));
        references.Add(new(parent.Type, UaNodeIds.HasComponent, finishMethod));
        references.Add(new(finish, UaNodeIds.FromState, child.Active));
        references.Add(new(finish, UaNodeIds.ToState, parent.Idle));
        references.Add(new(finish, UaNodeIds.HasCause, finishMethod));
        Number(nodes, references, finish, "TransitionNumber", FinishNumber);
        server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(nodes, addedReferences: references));
        var root = server.StateMachines.Create(new UaStateMachineOptions
        {
            NodeId = Id("EquipmentInstance"),
            Name = "Equipment",
            TypeDefinition = parent.Type
        });
        root.Activate();
        await server.StartAsync(endpoint, cancellationToken);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, cancellationToken); await client.OpenSessionAsync(cancellationToken);
        await CallAsync(client, root.NodeId, parent.Method, cancellationToken);
        var cycle = root.GetSubmachine(CycleName);
        await CallAsync(client, cycle.NodeId, child.Method, cancellationToken);
        if (cycle.Current.StateId != child.Active) throw new InvalidOperationException("The child method did not reach its declared active state.");
        var translated = await client.TranslateBrowsePathsToNodeIdsAsync(new TranslateBrowsePathsToNodeIdsRequest
        {
            BrowsePaths = new[] {
            new BrowsePath { StartingNode = root.NodeId, RelativePath = new RelativePath { Elements = new[] { CycleName,
                new UaQualifiedName(0, "CurrentState"), new UaQualifiedName(0, "Id") }.Select(name => new RelativePathElement {
                    ReferenceTypeId = UaNodeIds.HierarchicalReferences, IncludeSubtypes = true, TargetName = name }).ToArray() } } }
        }, cancellationToken);
        var path = translated.Results!.Single();
        if (path.StatusCode != UaStatusCodes.Good || path.Targets is not { Length: 1 })
            throw new InvalidOperationException("The hierarchical CurrentState path is missing or ambiguous.");
        var valueId = path.Targets[0].TargetId.NodeId;
        await ReadAsync(client, valueId, UaStatusCodes.Good, child.Active, cancellationToken);
        await CallAsync(client, root.NodeId, finishMethod, cancellationToken);
        if (root.Current.StateId != parent.Idle || cycle.Current.Active)
            throw new InvalidOperationException("The cross-level finish did not retire the active submachine state.");
        await ReadAsync(client, valueId, UaStatusCodes.BadStateNotActive, default, cancellationToken);
        root.Remove();
        if (server.StateMachines.Count != 0) throw new InvalidOperationException("The state machine tree did not release its directory capacity.");
        Console.WriteLine("PASS: hierarchical state machine, child TCP method, cross-level cause, canonical state and inactive quality.");
    }

    /// <summary>定义一台具体机器的两状态及真实方法原因，不复制官方状态机实现。</summary>
    private static UaSampleMachine Define(List<UaNode> nodes, List<UaModelReference> references, string name)
    {
        var model = new UaSampleMachine(Id(name + "/Type"), Id(name + "/Idle"), Id(name + "/Active"), Id(name + "/StartMethod"));
        var edge = Id(name + "/Start");
        nodes.Add(new(model.Type, NodeClass.ObjectType, new(1, name + "Type"), new(name + "Type")));
        nodes.Add(new(model.Idle, NodeClass.Object, new(1, "Idle"), new("Idle"), typeDefinition: UaNodeIds.InitialStateType));
        nodes.Add(new(model.Active, NodeClass.Object, new(1, "Active"), new("Active"), typeDefinition: UaNodeIds.StateType));
        nodes.Add(new(edge, NodeClass.Object, new(1, "IdleToActive"), new("Idle to active"), typeDefinition: UaNodeIds.TransitionType));
        nodes.Add(new(model.Method, NodeClass.Method, new(1, "Start"), new("Start")));
        references.Add(new(UaNodeIds.FiniteStateMachineType, UaNodeIds.HasSubtype, model.Type));
        foreach (var component in new[] { model.Idle, model.Active, edge, model.Method }) references.Add(new(model.Type, UaNodeIds.HasComponent, component));
        references.Add(new(edge, UaNodeIds.FromState, model.Idle)); references.Add(new(edge, UaNodeIds.ToState, model.Active));
        references.Add(new(edge, UaNodeIds.HasCause, model.Method));
        Number(nodes, references, model.Idle, "StateNumber", IdleNumber);
        Number(nodes, references, model.Active, "StateNumber", ActiveNumber);
        Number(nodes, references, edge, "TransitionNumber", StartNumber);
        return model;
    }

    /// <summary>标准状态和转换编号保存在真实只读UInt32属性上。</summary>
    private static void Number(List<UaNode> nodes, List<UaModelReference> references, UaNodeId owner, string name, uint value)
    {
        var id = Id(owner + "/" + name);
        nodes.Add(new(id, NodeClass.Variable, new(0, name), new(name), UaNodeIds.UInt32,
            new UaDataValue(UaVariant.FromUInt32(value)), typeDefinition: UaNodeIds.PropertyType));
        references.Add(new(owner, UaNodeIds.HasProperty, id));
    }

    /// <summary>业务NodeId使用稳定文本身份，所有协议身份均来自UaNodeIds具名常量。</summary>
    private static UaNodeId Id(string name) => new(name, 1);

    /// <summary>每个真实TCP方法都检查单项状态，服务成功不能掩盖方法失败。</summary>
    private static async Task CallAsync(UaClient client, UaNodeId owner, UaNodeId method, CancellationToken cancellationToken)
    {
        var result = await client.CallAsync(new CallRequest { MethodsToCall = new[] { new CallMethodRequest { ObjectId = owner, MethodId = method } } }, cancellationToken);
        if (result.Results!.Single().StatusCode != UaStatusCodes.Good) throw new InvalidOperationException("The hierarchical TCP method failed.");
    }

    /// <summary>活动读回同时验证品质和规范状态身份，停用时检查标准坏品质。</summary>
    private static async Task ReadAsync(UaClient client, UaNodeId node, uint status, UaNodeId state, CancellationToken cancellationToken)
    {
        var response = await client.ReadAsync(new ReadRequest { NodesToRead = new[] { new ReadValueId { NodeId = node, AttributeId = UaAttributeIds.Value } } }, cancellationToken);
        var value = response.Results!.Single();
        if (value.StatusCode != status || status == UaStatusCodes.Good && (value.Value?.Value is not UaNodeId actual || actual != state))
            throw new InvalidOperationException("The hierarchical TCP state value did not match its contract.");
    }
}

/// <summary>示例模型的业务身份集中保存，状态编号使用类内具名常量。</summary>
internal readonly record struct UaSampleMachine(UaNodeId Type, UaNodeId Idle, UaNodeId Active, UaNodeId Method);
