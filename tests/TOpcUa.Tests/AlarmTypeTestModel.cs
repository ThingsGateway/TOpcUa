using System.Linq;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>告警派生类型测试通过真实浏览关系读取字段和调用标准方法，不依赖实例内部路径编码。</summary>
internal static class AlarmTypeTestModel
{
    /// <summary>逐段解析标准浏览名，模型缺失或重名都会使真实消费者失败。</summary>
    internal static UaNodeId Resolve(UaServer server, UaNodeId root, params string[] path)
    {
        foreach (var name in path)
            root = server.AddressSpace.Browse(new BrowseDescription
            {
                NodeId = root,
                BrowseDirection = BrowseDirection.Forward,
                ResultMask = UaBrowseResultMasks.All
            }).Single(item => item.BrowseName.Name == name).NodeId.NodeId;
        return root;
    }

    /// <summary>本地读取保留节点公开借用合同，用于验证它不能串改条件内部输入或事件快照。</summary>
    internal static UaVariant Read(UaServer server, UaCondition condition, params string[] path)
    {
        Assert.That(server.AddressSpace.TryGetNode(Resolve(server, condition.NodeId, path), out var node), Is.True);
        var value = node!.Read(UaAttributeIds.Value);
        Assert.That(value.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        return value.Value!.Value;
    }

    /// <summary>历史事件沿用其冻结正文，不能用当前变量替代旧事件字段。</summary>
    internal static UaVariant EventValue(UaConditionSnapshot snapshot, string path)
        => snapshot.Event.Read(UaEvent.FieldKey(path.Split('/').Select(name => new UaQualifiedName(0, name)).ToArray(), UaAttributeIds.Value));

    /// <summary>运行控制经过正式对象关系、参数校验和条件状态提交。</summary>
    internal static ValueTask<CallMethodResult> Call(UaServer server, UaCondition condition, UaNodeId method, params UaVariant[] inputs)
        => server.AddressSpace.CallAsync(new CallMethodRequest { ObjectId = condition.NodeId, MethodId = method, InputArguments = inputs });
}
