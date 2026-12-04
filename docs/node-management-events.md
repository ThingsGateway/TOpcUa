# 单项节点管理与模型通知

四个标准节点管理服务已接入自动 ModelChange：AddNodes、AddReferences、DeleteNodes、DeleteReferences 使用现有源生成请求、客户端调用和服务器分派。每个实际成功的服务项独立提交一次代次并发送一次事件；同一请求内的错误项保留各自状态，不撤销先前成功项，也不生成假事件。直接调用 `CreateNode(AddNodesItem)`、`AddReference(AddReferencesItem)`、`DeleteReference` 或 `DeleteNode` 具有相同提交语义。

`AddNode(UaNode)` 和三 NodeId 参数的 `AddReference` 保留初始化构图用途。运行时需要完整批次原子性时使用 `ApplyUpdate`。暂存图不会发送中间单项事件；一次完整事务仍只发送原有的一批通知。

每条明细包含实际 Affected、提交后的 AffectedType 和标准动词。新建/删除节点的自身引用变化合并到 NodeAdded/NodeDeleted，其余受影响节点保留 ReferenceAdded/ReferenceDeleted。单向删除只报告实际移除的一侧，补回缺边不误报完整对侧，自引用只产生一条明细。远程引用只报告本地所有者，DeleteTargetReferences 决定保留节点是否确实失去引用；遗留引用以后被删除时继续准确报告。

这条路径按实际差异收集有界明细，避免为每个节点管理项复制整个图。4096条以内保留完整明细，更多时发送基础刷新事件；原有累计字节预算也会使长身份降级。没有静默截断。NodeVersion所有者另行去重，因此同一所有者在创建时同时得到类型逆边与父组件正边只推进一次，明细超额后全部现有版本仍然更新。属性新建、脱离或退役均按提交后的真实所有权处理，见 [NodeVersion](node-version.md)。

管理作用域按“提交锁→模型锁”的顺序取得现有锁；事件回调在模型锁释放后执行。失败或观察器异常后的记录和锁会正常归还。服务器沿原有通知路径处理停止、报告失败和基础事件回退，通知失败不能伪称已经提交的图被回滚。未订阅时不会为模型通知创建调度器或编码事件正文。

## 使用示例

完整入口为 [SampleModelChanges.cs](../samples/TGateway.OpcUa.QuickStart/SampleModelChanges.cs)，运行普通QuickStart即可：

```powershell
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart/TGateway.OpcUa.QuickStart.csproj -c Release -f net10.0 -- roundtrip opc.tcp://127.0.0.1:48450/managed-model
```

示例在同一个模型通知流内用AddNodes创建Int32变量，核对目录失效并经TCP读出17，再用DeleteNodes删除，验证通知送达且旧身份返回BadNodeIdUnknown。失败清理采用独立的五秒期限。输出包含：

```text
PASS: AddNodes/DeleteNodes emitted model events; the exact value was readable before retirement.
```
