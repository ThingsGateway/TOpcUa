# 独立有限状态机

`UaServer.StateMachines` 从地址空间中的真实 `FiniteStateMachineType` 子类型创建实例。标准类型、字段身份、方法参数和过滤模型使用编译期源生成；运行时不加载官方实现，也不使用反射或动态生成 CLR 类型。完整业务模型与可运行的 TCP 用法见 [SampleStateMachines.cs](../samples/TGateway.OpcUa.QuickStart/SampleStateMachines.cs)。

已实现有限状态机、状态与转换继承、原因方法、普通与表达式 Guard、Choice/Else、可用集合、转换事件及标准告警效果，并增加[层级子机与跨层转换](hierarchical-state-machines.md)、[普通类型成员与独立组件机器](machine-members.md)。Programs合同见[程序](programs.md)，独立及[状态所属程序](owned-programs.md)已有专属生命周期；其余标准对象继续实施。

## 实例及模型合同

宿主先安装具体状态机类型、状态对象、转换对象和关系。状态的 `StateNumber`、转换的 `TransitionNumber` 都是必需的 Good/UInt32 标量属性，各自在图内唯一。`FromState`/`ToState` 必须唯一且属于图。最多一个 `InitialStateType`；未声明初始状态时，激活必须指定状态。

状态与转换保留在类型声明上。实例只安装实际状态变量、业务变量、原因方法及其参数、Guard 和属性。`CurrentState.Id`、`LastTransition.Id`、事件及可用集合均使用最初声明身份；派生副本通过限定名覆盖，不能改变原编号、类型及端点。具体基类型的派生不能增加同层状态或边沿。原因、Guard 和效果沿声明继承，派生新增效果不会清除祖先效果。

```csharp
var machine = server.StateMachines.Create(new UaStateMachineOptions
{
    NodeId = new UaNodeId("Equipment", 1),
    Name = "Equipment",
    TypeDefinition = equipmentStateTypeId,
    EventType = concreteTransitionEventTypeId,
    GuardEvaluator = context => permits.IsAllowed(context.MachineId, context.GuardId)
});

machine.Activate();
machine.Transition(startTransitionId);
UaStateMachineSnapshot snapshot = machine.Current;
machine.Deactivate();
machine.Remove();
```

上述类型、转换及事件身份由宿主的业务模型提供；标准身份统一使用 `UaNodeIds`。`EventType` 可省略，若提供则必须是具体 `TransitionEventType` 子类型。每个事件效果须在机器类型上有对应的 `GeneratesEvent` 声明；抽象效果须由配置的具体子类满足。每次实际通过的转换都会报告对应效果，`SourceNode` 为真实机器实例，状态与转换的 Id、名称、编号及时间均使用完整标准路径。

## 动态状态及方法

`Activate` 选择声明初始状态或显式状态；重复激活和非法边沿返回 `BadInvalidState`。停用保留最近转换历史，`CurrentState`、`LastTransition` 及子属性返回 `BadStateNotActive`。重新激活且没有新转换时不会伪造最近转换或时间。

`SetAvailable(states, transitions)` 将可用集合限制为类型图的子集，复制输入并拒绝外部或重复身份。`null` 恢复类型全图，空数组表示无可用项。它们描述实例提供的完整状态/转换集合；当前能否调用方法另外由当前状态和出边决定。活动状态不能在未停用时被移出可用集合。

原因方法使用本实例签名、参数节点和 `Executable`，不会改变类型方法的执行标记。客户端可以使用实例方法身份，也可以按标准 Call 使用类型方法身份解析实例覆盖。类型方法既可有绑定签名，也可只公布真实 `InputArguments`/`OutputArguments` 和可选输入描述；后者用源生成 `Argument` 解码建立实例签名。缺失、歧义及错类型的元数据在模型事务或编译时拒绝。

需要业务输入语义或输出时配置 `MethodHandler`。它在转换准备期间同步运行，返回值先按签名验证；业务错误、异常及损坏输出不会推进状态。回调可以读取不可变 `Current`，不得递归写入状态机或改变模型。捕获内部重入异常也不能让原批次提交。模型方法合同变化时旧实例拒绝继续使用不同签名。

## Guard 与 Choice

`GuardVariableType.Value` 是面向人的 `LocalizedText`，普通 Guard 的真假由宿主 `GuardEvaluator` 决定。一个边沿的多个 Guard 全部为真才可执行。没有普通 Guard 评估器时不会默认放行。

`ExpressionGuardVariableType.Expression` 是实例上的真实 `ContentFilter`，限定为基本运算符。支持常量、后继元素、`SimpleAttributeOperand` 和 `AttributeOperand`，将类型变量声明绑定到本实例，按当前值及品质求值；显式外部变量必须由实例引用。事件 `OfType` 等高级图运算、循环元素及歧义路径会拒绝。表达式正文变化会重新编译，普通输入值变化复用已有计划和工作区。

Choice 是立即退出的伪状态。引擎先准备完整 Choice 链，再一次发布最终稳定状态；出边不能声明方法原因。多个真分支按声明顺序选择首个。Else 只能独占一个出边的 Guard，且每个 Choice 最多一个；仅在其他可用出边全假时使用。无后继或循环会拒绝整批，不泄漏首段状态或告警效果。

## 效果、容量与生命周期

守卫、整条 Choice 链、事件及全部告警控制先验证，再在模型协调门和报告门内提交；取消在提交前生效，停止不能切断已批准的报告批次。四种标准告警效果的去重、冲突和来源合同沿用[条件与告警](conditions.md#状态转换告警效果)。

目录容量由 `MaximumStateMachines` 固定，默认 1024，零禁用。单机器最多 64 层类型、256 个状态、1024 个转换/方法、4096 个实例节点，单次 Choice 链最多 256 步。未使用状态机时不创建目录或后台轮询。动态字段读取和订阅采样只读取不可变视图，不进入状态机写入协调门。删除、同身份替代、父节点或任意所属字段退役都会永久关闭旧句柄并释放目录容量；卸载只操作原节点对象。

## 使用例子

```powershell
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart -c Release -f net10.0 -- state-machines-roundtrip opc.tcp://127.0.0.1:48531/state-machines
```

例子安装真实设备图，先验证联锁拒绝，再经 TCP 写实例输入、调用类型方法，读取规范状态 Id，最后检查停用后的坏品质。标准字段、方法、事件和采样还由 `RealTcpCallsAndNotificationsUseTheStandardStateMachineContract` 直接验证。
