# 变量异步业务写入

变量需要等待设备、数据库或 RPC 确认时，在 `UaNodeOptions.ValueWriterAsync` 中完成业务操作并返回 UA 状态。服务器先校验写入权限和类型，收到成功结果后才更新节点值。返回 Bad 或 Uncertain 状态时保留原值。

```csharp
var node = new UaNode(new UaNodeId("Setpoint", 1), NodeClass.Variable,
    new UaQualifiedName(1, "Setpoint"), new UaLocalizedText("设定值"),
    UaNodeIds.Int32, new UaDataValue(UaVariant.FromInt32(10)), writable: true,
    options: new UaNodeOptions
    {
        ValueWriterAsync = async (context, cancellationToken) =>
        {
            var requested = context.Value.Value!.Value.GetInt32();
            if (requested < 0) return UaStatusCodes.BadOutOfRange;
            return await device.WriteSetpointAsync(requested, cancellationToken);
        }
    });
server.AddressSpace.AddNode(node);
```

示例中的 `device.WriteSetpointAsync` 由宿主提供，返回 `ValueTask<uint>` 或 `Task<uint>`。`context.User` 是已经验证的会话主体，包含用户身份和会话令牌；可信本地调用可以为空。`context.Value` 包含请求品质和源时标，`context.IndexRange` 表示本次替换的选区。

委托在节点锁和模型锁之外等待，其他读取和写入仍可运行。每个回调拥有独立的值快照，保留或修改其中的数组、扩展正文不会修改最终节点值。选区写入成功时合并当前未选中的元素。

取消令牌包含服务期限、客户端 Cancel 和连接关闭。业务实现应遵守取消，并在返回成功前完成外部写入。服务器提交本地节点值前还会复核原节点实例、声明和当前权限；删除、同 ID 替换、授权撤销或取消会拒绝迟到提交。外部设备已经完成的操作由宿主负责其事务和补偿。

`ValueWriterAsync` 适用于 `Variable`，每个节点只能选择一个业务写处理器。普通节点沿用同步写入。`UaNode.Write` 不执行异步委托；服务器主动发布采集值仍使用 `UpdateValue`。

可运行示例演示等待业务确认时读取旧值、确认后读取新值、拒绝后保留新值：

```powershell
python eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart -c Release -f net10.0 -- async-write-roundtrip opc.tcp://127.0.0.1:48491/async-write
```

源码：[SampleAsyncValueWrite.cs](../samples/TGateway.OpcUa.QuickStart/SampleAsyncValueWrite.cs)。
