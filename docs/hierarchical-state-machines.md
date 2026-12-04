# 层级有限状态机

专用Program也可作为真实状态子机，父状态进入/退出、结果/诊断保留、程序预算与整组删除见[状态所属Programs](owned-programs.md)。父子共享标准状态声明时，所属机器本地端点优先；仅查询后代且匹配多个实例路径仍拒绝歧义。父业务类型应以同限定名/编号/StateType覆盖所属状态，再挂接业务子机，避免修改全局标准声明。

`UaServer.StateMachines.Create` 一次编译并安装整棵状态机树。基础合同见[状态机](state-machines.md)，TCP 例子见 [SampleHierarchicalStateMachines.cs](../samples/TGateway.OpcUa.QuickStart/SampleHierarchicalStateMachines.cs)。实现依据 OPC 10000-16 的 4.4.6、4.4.16～4.4.19、4.5；业务逻辑独立实现，标准字段和协议编解码使用源生成。

## 声明和实例

子机声明是父机器类型以 `HasComponent` 拥有的 Object，所属状态通过 `HasSubStateMachine` 指向它。两者属于同一父机器，每个子机最多一个所属状态。孤立、多父、Choice拥有子机、递归类型和歧义端点在创建前拒绝。

状态和转换对象保留在类型上。子实例各自拥有字段、方法、Guard、业务变量和可用集合；相同类型可在兄弟路径复用。`Submachines` 为只读直接子机列表，`Parent`、`ParentStateId` 表示真实所属关系。

```csharp
var equipment = server.StateMachines.Create(options);
var cycle = equipment.GetSubmachine(new UaQualifiedName(1, "Cycle"));
equipment.Activate();
equipment.Transition(enterCycleTransitionId);
UaStateMachineSnapshot current = cycle.Current;
equipment.Deactivate();
equipment.Remove();
```

## 活动状态与跨层转换

进入父状态时，其具有 `InitialStateType` 的子机自动激活；没有初态的子机保持停用，所属父状态活动后可显式 `Activate(stateId)`。父退出或停用关闭全部后代。重新进入从子机初态开始，旧状态和最近转换作为历史保留。停用子机的 `CurrentState`、`LastTransition` 及子属性返回 `BadStateNotActive`。

`FromState`、`ToState` 支持本机和后代状态，解析只依赖正向引用。显式叶目标优先于默认初态，并一次进入所需父状态。兄弟转换按共同祖先分叉，未退出的中间状态保留进入时间。

共享类型的状态若对应多个实例路径，父边沿只用该状态 NodeId 无法唯一定位时明确拒绝；可使用规范状态可区分的子类型建模。同类型子机各自的本地边沿不受影响。具体基型的派生允许新增子机和跨层边沿，仍禁止新增同层状态或同层边沿。

## 事务、事件和时间

一次操作先准备整树进入/退出、Choice链、Guard、业务输出、事件和告警效果，再发布单份不可变整树视图。Guard拒绝/异常、取消、业务失败、不可用目标或无后继Choice均不改变任一快照；同步回调禁止重入写入或改变模型。

子机本地事件的 `SourceNode` 使用子机，跨层边沿使用拥有该转换的机器。From/To Id保持首次类型声明身份。方法 `Executable` 检查来源子机与祖先活动路径。

祖先 `StateTime`、`LastTransition.Id`、`TransitionTime` 只反映真实本地状态和该机器拥有的转换。`EffectiveTransitionTime` 跟随后代最近进入时间；`EffectiveDisplayName` 使用最深活动后代显示名，并行分支选择声明顺序中最后一个活动分支。

## 模型和生命周期

显式业务Object、变量、HasProperty成员以及标准动态字段额外属性建立真实独占节点，可变数组深复制并保留维度。值与Expression正文可更新；Guard、字段结构、方法签名或子机结构变化要求重建实例，旧绑定不会静默省略新增成员。普通转换复用模型代次缓存，不重复扫描整树原节点。

任一所属原节点、父对象、类型或子机声明删除/替代会永久退役整树。根或子句柄 `Remove` 均按原对象所有权卸载整树，停止关闭全部句柄。根和后代均计入服务器配额；单树最多128台、32层、16384实例节点，单机原边界及整批256步Choice保持。

## 使用例子

```powershell
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart -c Release -f net10.0 -- hierarchical-machines-roundtrip opc.tcp://127.0.0.1:48531/hierarchy
```

例子经TCP调用父/子类型方法、按完整路径读取子机规范状态、跨层返回父初态，再核对坏品质与卸载。事件和采样由协议用例直接验证。
