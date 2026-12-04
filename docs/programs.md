# Programs

`UaServer.Programs` 在独立宿主上提供 Part 10 程序类型与调用实例，不需要 TGateway 宿主。标准模型、四状态、九转换、五种控制方法及客户端入口从人工维护声明源生成；运行行为独立实现。完整例子为 [SamplePrograms.cs](../samples/TGateway.OpcUa.QuickStart/SamplePrograms.cs)。

```powershell
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart/TGateway.OpcUa.QuickStart.csproj -c Release -f net10.0 -- programs-roundtrip opc.tcp://127.0.0.1:48493/programs
```

例子定义一个具有 `ProcessedCount` 最终结果的业务程序，经真实 TCP 执行 Start、Suspend、Resume、Halt、Reset、Start、Halt，读取最终结果及真实会话诊断，检查七个转换事件，再通过 DeleteNodes 删除已停止实例。目标框架为 `net10.0`。

## 类型、实例和控制

先用 `DefineType(UaProgramTypeOptions)` 定义业务类型，再用 `Create(UaProgramOptions)` 创建实例。标准根类型也可创建无最终字段的程序。`FinalResultFields` 是有序 `Argument[]`，决定 `FinalResultData` 对象下的真实只读变量及准备器的输出顺序；注册时独占复制声明。

`UaProgramClient` 借用已激活的 `IUaServiceTransport`，不创建会话或接管连接。五个源生成入口 `StartAsync`、`SuspendAsync`、`ResumeAsync`、`HaltAsync`、`ResetAsync` 使用标准 Call，支持派生类型的实际输入和输出。标准类型方法为不可执行原型，ObjectId 为实例时解析到该实例的方法。`ControlMethods = null` 提供五控制，空数组全部省略，显式数组只提供指定标准身份；重复或未知身份在安装前拒绝。

`Creatable` 类型提供可浏览的 `Create` 方法。本实现的明示创建合同为输入 `RequestedNodeId: NodeId`、`Name: String`，输出 `ProgramId: NodeId`；Part 10 没有规定统一创建签名。`InstanceDefaults` 固定创建配置，身份和类型由真实请求决定。本地可信 Create 可用于不可远程创建的类型。

类型继承最多64层，含标准 ProgramStateMachineType；第65层在注册前拒绝。实例数量计入本类型及全部祖先，零容量禁止创建，正常删除、自动删除及外部替代归还容量。标准 XML 的 MaxInstanceCount、MaxRecycleCount 为 UInt32，本实现使用 `UaProgramTypeOptions.Unlimited`（UInt32 最大值）表示无限制；RecycleCount 保持标准 Int32，禁止回绕。

## 状态和事务

| 来源 | 方法或内部刺激 | 目标 |
| --- | --- | --- |
| Halted | Reset | Ready |
| Ready | Start / Halt | Running / Halted |
| Running | Suspend / Halt | Suspended / Halted |
| Running | 内部 RunningToReady | Ready |
| Suspended | Resume / Halt / Reset | Running / Halted / Ready |

创建初态只允许 Ready 或 Halted，与整棵子机在模型发布前一次安装。普通有限状态机可作为加工子机；父状态控制其进入、退出和卸载，子机的独立方法不冒充程序控制。程序的[普通类型成员与独立组件机器](machine-members.md)另有真实继承展开、方法和完整路径句柄；独立组件不受程序活动状态控制，组件方法与转换不改程序控制诊断。

普通组件中的独立 Program 使用自己注册类型的默认配置，独立保存诊断、结果和重复次数，整组累计本类型及共享祖先容量。通过 `Programs.Get(componentMachine.NodeId)` 获取原程序句柄；专属 `UaProgram.Remove`、客户端删除与 AutoDelete 只卸载该程序拥有的子树，保留容器和兄弟。完整例子为 [SampleComponentPrograms.cs](../samples/TGateway.OpcUa.QuickStart/SampleComponentPrograms.cs)，入口 `component-programs-roundtrip`。真正由 `HasSubStateMachine` 关联的[状态所属 Program 子机](owned-programs.md)由父状态控制活动性，保留自己的结果/诊断和重复预算，不能被客户端单独删除；可信宿主Remove和显式AutoDelete按原组退场。例子为 `owned-programs-roundtrip`。

标准 XML 同时将 Reset 声明为 SuspendedToHalted 与 SuspendedToReady 的原因。模型保留全部标准 HasCause 引用，运行明确选择 **Suspended Reset → Ready**，与冻结官方 `ProgramStateMachineState.CauseMappings` 一致，不按转换数组顺序任选。来源及唯一差异见 [programs.json](baseline/programs.json)，`eng/verify_programs.py` 独立核对四状态、九转换、五原型和八个运行原因。

Guard、派生方法输出、中间值、终态结果、诊断和事件先准备，随后与整树状态在同一代次发布。输出签名、取消、重入、模型变更或效果准备失败不能部分推进程序。已完成失败方法更新最后方法错误诊断；取消不伪造完成记录。没有状态边沿的成功附加业务方法也更新方法诊断，保持最近转换历史。

MethodHandler 与 TransitionHandler 是同步纯准备回调，不能执行不可回滚设备动作或修改程序/地址空间。模型批次版本与低层实际写入戳共同检测回调中的 AddNode、引用及 URI 修改，阻止程序状态继续提交。违规业务回调已经执行的外部动作或直接模型写入不自动回滚；宿主须在自身设备生命周期中安排这些副作用。

## 结果、诊断和事件

IntermediateResult 为 BaseDataType 变量合同，随每次 ProgramTransitionEvent 发送。FinalResultData 是对象，终态结果必须完整满足所属类型的个数、数据类型、秩和每维上限，提交前深复制正文和维度。尚无结果时读取返回 BadNoData。**Reset 保留最终结果及源时标，真正开始下一轮时才清除。** 首次 Start 不增加重复次数，后继 Start 加一，Suspend/Resume 不增加。

ProgramDiagnostic2Type 和全部标准子字段来自同份快照，保存实际创建会话/客户端名、最后方法会话、参数定义和实际输入/输出、方法结果及 UTC 时标。SessionId 与 AuthenticationToken 分开保存，使用真实 CreateSessionResponse 身份；本地创建不伪造客户端来源。宿主取得的诊断及最终结果均为独占副本。`Diagnostics = false` 真实省略诊断节点。

抽象程序转换及审计事件绑定到注册的具体子类。每个声明的具体效果分别报告，按最终类型去重，标准默认效果保留。程序审计仅在 `server.Auditing` 开启时发送。失败审计保持原状态和精确错误，不伪造成功边沿；内部刺激不虚构控制方法主体。

## 删除和检查点

客户端 DeleteNodes 只允许 Deletable 且 Halted 的程序根，不允许单删内部字段。可信宿主 Remove 可卸载任意状态的整棵程序。AutoDelete 在真实进入 Halted 后先报告最终事件再删除模型；以 Halted 创建不立即删除，成功 Call 仍可完成并返回成功。

最终事件在队列及重传缓存中保存原实例权限，持久检查点恢复后保留原 EventId 和原角色表。每次交付/重传重新解析动态角色，同编号的新宽权限对象不能放行旧正文。外部删除或替代原类型、辅助节点或实例会退休旧所有权及所属程序；清理针对原节点对象，不删除替代节点。停止后旧句柄和动态字段失效。
