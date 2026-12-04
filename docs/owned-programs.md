# 状态所属 Programs

`HasSubStateMachine` 关联的 Program 是父状态图的真实子机，使用注册类型的 `InstanceDefaults` 和专属程序引擎。它与[普通组件中的独立程序](machine-members.md#普通组件中的-programs)采用不同的活动和删除边界。可执行例子为 [SampleOwnedPrograms.cs](../samples/TGateway.OpcUa.QuickStart/SampleOwnedPrograms.cs)。

```powershell
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart -c Release -f net10.0 -- owned-programs-roundtrip opc.tcp://127.0.0.1:48545/owned
```

例子由父 Program 的 Running 状态拥有 Processing 程序。客户端分别控制父子，读取最终结果及真实会话诊断，验证父级暂停/恢复保留结果和重复次数、子级真实重新 Start 清除结果并累计一次重复，客户端单删被拒绝。最后由宿主移除子程序，核对原组完整退场。目标框架为 `net10.0`。

## 声明与活动

父类型通过 `HasComponent` 拥有子机声明，父状态以 `HasSubStateMachine` 关联同一个声明。子类型必须先经 `Programs.DefineType` 注册；仅有类型定义而没有专属注册时，整组返回 `BadTypeDefinitionInvalid`，不会安装缺少结果、诊断和容量引擎的实例。

父子都从 ProgramStateMachineType 继承时，所属状态应在父业务类型下覆盖，保留原 BrowseName、StateNumber 和 StateType，再把子机挂到这个业务声明。不要把业务子机直接挂到全局共享标准状态上；例子的 Running 覆盖从标准 StateNumber 节点读取原值，标准身份全部使用具名目录。父级自身转换优先解析其本地状态；只查询后代且存在多个匹配路径时，仍明确拒绝歧义。

```csharp
UaStateMachine childMachine = parentProgram.GetSubmachine(
    new UaQualifiedName(1, "Processing"));
UaProgram childProgram = server.Programs.Get(childMachine.NodeId);
```

安装即登记全部程序及其类型/祖先容量，未活动子机也占用实例数。父状态活动时，子程序按自己默认的 Ready 或 Halted 进入；父初态已拥有子机时，两者在模型发布前一起初始化。不能绕过父状态准入独立激活。诊断、可选控制、结果、权限和准备器属于子程序自身类型。

父退出只停用子程序，保存最近状态、转换、最终结果和真实方法诊断，不伪造 Halt、Reset 或新的终态结果。重新进入父状态采用子程序配置初态，保留上一轮结果与已用重复次数；下一次真实 ReadyToRunning 才清除结果并累计重复，不能靠父状态重入重置预算。

显式激活和跨层初始化只允许 Ready/Halted；Running/Suspended 必须经过本程序真实控制边沿，非法初始化返回 `BadInvalidState`，整组保持原快照。初始化不产生本程序转换事件、方法来源或最终结果，真实本机九条边沿仍采用原 Programs 合同。

## 删除与事务

状态所属子机不能从固定父图单独分离，实际 Deletable 属性固定为 false，客户端 DeleteNodes 返回 `BadNoDeleteRights`。可信宿主 `UaProgram.Remove` 按原所有权组卸载父、子和兄弟；显式配置 AutoDelete 的状态子程序，在真实终态结果及最终事件提交后，同样卸载原组。初态 Halted、普通父状态退出或无真实终态结果的跨层初始化不触发自动删除。

普通组件中的独立 Program 继续只删除自己拥有的子树。状态所属程序内部也可以拥有独立组件程序；独立后代退场时，状态所属容器与外层父图仍存活。生命周期按真实模型父对象与状态机 Parent 分别判断，不依靠 NodeId 字符串猜测。

Guard、业务方法、结果、取消和回调重入沿原整组准备/提交边界。失败不能只推进子程序、诊断、父有效显示或结果；修正后继续正常业务。原声明/类型/所属节点删除或同身份替代退役原组，替代节点不被误删；停止后旧程序和动态字段明确失效。

最终事件在自动退场后仍以原身份和原权限交付、重传。普通事件遵守来源存活与权限检查，测试在来源存活时消费 Start，在退场后消费并重传最终 Halt；不把普通历史通知当作已完成删除的权限快照。
