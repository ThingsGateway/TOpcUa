# 状态机的普通类型成员与组件机器

有限状态机与 Programs 的普通业务对象会展开真实 ObjectType、VariableType 的继承成员。普通组件中声明的有限状态机拥有独立状态，使用同一所有权组安装和卸载。可运行入口为 [SampleMachineMembers.cs](../samples/TGateway.OpcUa.QuickStart/SampleMachineMembers.cs)，基础合同见[状态机](state-machines.md)、[Programs](programs.md)。

## 普通类型成员

类型成员按基类型、派生类型、实例声明的顺序以完整 QualifiedName 合并。覆盖保留原节点类别、引用类别及兼容的数据类型、秩和维度上限；继承变量上的属性继续保留。Object 和 Variable 的隐式类型成员都参与实例化，类型、声明、方法签名及原节点参与生命周期验证。

每条实例路径有自己的变量、方法、参数和属性。可变值及维度深复制，实例写入不修改类型默认值、兄弟或另一个根实例。重复使用同一成员类型时，不能按一个声明 NodeId 随意选择实例；Guard 可使用完整限定浏览路径。

普通组件方法使用真实父 ObjectId，支持类型方法身份、继承覆盖、源生成 Argument 编解码及可选尾参数。宿主配置原有 `MethodHandler` 提供业务结果；可选输入的内部填充不增加响应 `InputArgumentResults` 的条数。参数错误、坏输出、业务拒绝、取消和重入均保持原状态，失败后的有效调用可继续完成。组件方法不更新外层 Programs 控制诊断。

结构或签名变化要求移除并重建原所有权组，不能让旧实例静默省略新增字段。普通值或 Expression 正文更新不要求重建。单条成员递归路径有 100 层边界，类型继承最多 64 层；同时遵守单机 4096 节点与整组 16384 节点预算。

## 独立组件机器

普通 Object 内以 HasComponent 声明的有限状态机先准备根和独立图，再与所属组一次安装。组件机器可在外层停用时运行，外层进入、退出和停用不改变其状态；组件机器内部仍可声明由自身状态控制的层级子机。`HasSubStateMachine` 所属状态子机沿用父状态控制的活动规则。

```csharp
var controller = program.GetComponentMachine(
    new UaQualifiedName(1, "First"),
    new UaQualifiedName(1, "Controller"));
controller.Activate();
controller.Transition(startTransitionId);
UaStateMachineSnapshot snapshot = controller.Current;
```

`UaProgram` 与 `UaStateMachine` 都提供 `GetComponentMachine`，按非空、最多 100 项的 HasComponent 限定路径解析，并核对目标确实属于原所有权组。外部引用不能借用其它组的句柄。独立组件根的 `Parent` 为空；`Submachines` 只列真正状态子机，`GetSubmachine` 保持原合同。

每台机器的状态字段、可用集合、Guard 变量、方法及事件来源独立。组件转换不改外层的本地历史、有效时间、程序结果或控制诊断。相同类型可在兄弟路径复用；组件与状态子机共用 32 层、128 台及服务器剩余额度，递归和越界在发布前拒绝，不占用节点或目录容量。

原声明、类型、父对象或任一所属节点删除／替代会退役整个组。普通机器句柄的 `Remove` 卸载原组并释放额度，不删除同编号替代节点；停机后旧动态字段和方法失效。

## 普通组件中的 Programs

组件声明的 TypeDefinition 为已注册 Program 类型时，安装采用该类型自己的 `InstanceDefaults`，包括初态、五控制集合、诊断、权限、Guard、方法和转换准备器、Deletable 与 AutoDelete。真实组件路径决定实例身份和父对象；每个程序拥有独立结果、重复次数及真实创建／方法会话诊断。未注册 Program 类型明确拒绝，不能展开成缺少专属引擎的普通机器。

先构造整组，再按全部程序及其共享祖先累计容量；通过后才原子发布模型并登记 `InstanceCount`，安装失败不占数量。`UaServer.Programs.Get(nodeId)` 返回目录仍拥有的原程序句柄；可先用 `GetComponentMachine` 解析完整路径，再以其 NodeId 获取专属 API。

```csharp
var machine = container.GetComponentMachine(
    new UaQualifiedName(1, "First"), new UaQualifiedName(1, "Controller"));
var program = server.Programs.Get(machine.NodeId);
ProgramDiagnostic2DataType diagnostic = program.Diagnostic;
program.Remove();
```

宿主 `UaProgram.Remove`、允许的客户端 DeleteNodes 和 AutoDelete 只退役这个独立程序及其拥有的后代，保留外层容器和兄弟。AutoDelete 先报告最终事件，队列／重传仍保留原 EventId 与权限。退场机器保持原固定槽位，动态读取在并发删除期间返回合法视图或退役品质，不产生空数据载体。

此能力适用于普通组件中的独立程序根。Program 类型由 `HasSubStateMachine` 关联时采用[状态所属程序](owned-programs.md)合同：父状态控制活动性，客户端不能单独删除，可信宿主移除及显式AutoDelete按原组退场。两种拓扑都使用专属程序引擎。

## TCP 示例

在项目根目录运行：

```powershell
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart -c Release -f net10.0 -- machine-members-roundtrip opc.tcp://127.0.0.1:48541/members
```

示例创建两个相同类型的组件，真实 TCP 写入 First.Target 并核对 Second.Target 保持默认值，调用继承方法且省略可选尾参数，再写入 First.Controller 的联锁并调用类型原因方法。最后核对另一控制器未启动，外层程序仍为 Running，最后程序控制诊断仍为 Start。

独立组件程序例子为 [SampleComponentPrograms.cs](../samples/TGateway.OpcUa.QuickStart/SampleComponentPrograms.cs)：

```powershell
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart -c Release -f net10.0 -- component-programs-roundtrip opc.tcp://127.0.0.1:48544/components
```

例子通过源生成 `UaProgramClient` 控制三个内嵌程序，TCP读取诊断和最终结果，客户端删除第一个后继续运行第二个，再验证第三个自动删除且容器仍存活。第二个 Reset 后保留结果，最后移除原容器并核对全部目录归零。
