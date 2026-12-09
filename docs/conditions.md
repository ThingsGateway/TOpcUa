# 条件、告警与客户端目录

独立宿主通过 `UaServer.Conditions` 创建条件，通过源生成的 `UaConditionClient` 调用标准方法；`UaConditionCache` 消费现有 `UaPublishStream` 的事件通知。目录、订阅、认证及存储均属于独立驱动，不启动 Gateway。

## 状态转换告警效果

可信宿主在设备完成真实转换后调用 `server.Conditions.ApplyTransitionEffects(machineId, transitionId)`，返回可观察控制状态实际改变的告警数。来源须为真实StateMachineType实例与属于该实例或其类型祖先的TransitionType。四种具体引用 `HasEffectDisable`、`HasEffectEnable`、`HasEffectSuppressed`、`HasEffectUnsuppressed` 及其子引用执行控制；普通HasEffect只描述效果。此入口不执行通用状态机或Programs。

直接告警只控制目录拥有的原实例；Object/Variable目标按HasNotifier/HasEventSource通知子树选择，环和重叠去重；告警类型目标只控制包含状态机的Object通知子树内匹配的告警。禁用告警可重新启用。远端目标、无归属转换、失效来源、相反启禁/抑制、非目录告警或超过256条具体效果声明均在提交前整批拒绝；预取消亦无副作用。

显式抑制与人工控制共用控制位，并与自动来源求OR。禁用报告Retain=false并保留未处理分支；启用恢复资格并建立统计基线，不增加物理激活次数。禁用期间只改变抑制位不报告；一次组合控制只生成一次当前事件，重复指令不改变EventId。提交共用模型协调锁与事件报告门，停机不能切断已校验批次中的两个告警；不承诺对任意进程或内存故障回滚。

[SampleAlarmEffects.cs](../samples/TGateway.OpcUa.QuickStart/SampleAlarmEffects.cs) 经TCP读回并确认原事件：

```powershell
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart/TGateway.OpcUa.QuickStart.csproj -c Release -f net10.0 --no-restore -- alarm-effects-roundtrip opc.tcp://127.0.0.1:48539/alarm-effects
```

## 信任列表过期告警

TrustListOutOfDateAlarmType使用 `UaTrustListAlarmOptions` 配置TrustListId、LastUpdateTime、UpdateFrequency。`UpdateTrustList`先验证元数据与分支容量，再原子更新并立即评估；`EvaluateTrustList`由宿主主动评估。不启动隐式PKI读写或轮询器。UTC到期点包含等号，用ticks差避免日期相加溢出；Local转换UTC，Unspecified解释为UTC。非正频率关闭过期判断并恢复活动输入，保持EnabledState；同值不报告，旧分支确认资格保留。

```csharp
var trustAlarm = server.Conditions.Create(new UaConditionOptions
{
    NodeId = new UaNodeId("TrustListAlarm", 1), Name = "TrustListAlarm",
    EventType = UaNodeIds.TrustListOutOfDateAlarmType,
    TrustListAlarm = new UaTrustListAlarmOptions
    {
        TrustListId = new UaNodeId("ApplicationTrustList", 1),
        LastUpdateTime = DateTime.UtcNow, UpdateFrequency = TimeSpan.FromDays(7)
    }
});
trustAlarm.EvaluateTrustList();
```

[SampleAlarmTypes.cs](../samples/TGateway.OpcUa.QuickStart/SampleAlarmTypes.cs) 的 `alarm-types-roundtrip` 同时验证TCP标准元数据和过期后更新立即恢复。

## 标准自动告警汇总

`UaServer.Conditions.CreateSummary` 安装真实 `AlarmStateVariableType` 变量及六个标准 `HasProperty` 属性。根值为 `AlarmMask`（线格式 UInt16），三个计数为 UInt32，最高严重程度为 UInt16，`Filter` 保留名义 `ContentFilter` 类型；两种数据类型均复用协议源生成目录，不重复安装。汇总根通过 `HasComponent` 挂在指定 Object 或 Variable 下。

```csharp
var summary = server.Conditions.CreateSummary(new UaAlarmSummaryOptions
{
    NodeId = new UaNodeId("PlantAlarmSummary", 1),
    Name = "PlantAlarmSummary",
    ParentId = UaNodeIds.Server
});
var pending = summary.Current.UnacknowledgedCount;
summary.UpdateFilter(new ContentFilter
{
    Elements = new[] { new ContentFilterElement
    {
        FilterOperator = FilterOperator.GreaterThanOrEqual,
        FilterOperands = new[]
        {
            UaMessageEncoding.EncodeExtension(new SimpleAttributeOperand
            {
                TypeDefinitionId = UaNodeIds.BaseEventType,
                AttributeId = UaAttributeIds.Value,
                BrowsePath = new[] { new UaQualifiedName(0, "Severity") }
            }),
            UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = UaVariant.FromUInt16(700) })
        }
    } }
});
summary.UpdateFilter(null);
```

Server 父节点汇总本服务器全部启用告警；其他父节点包含自身来源及沿真实正向层级引用可达的 Object/Variable 后代，环和多路径去重。模型提交后重建范围，普通报告复用来源集合。普通 Condition 和 AcknowledgeableCondition 不参与。`ActiveCount` 只计当前活动告警；`UnacknowledgedCount` 和 `UnconfirmedCount` 按仍待处理的真实分支计数，包含历史代次。最高严重程度采用相同范围。没有待处理对象时对应严重程度为零；未启用复核的条件对复核计数贡献为零。禁用退出全部计数，重新启用恢复未完成状态。

过滤器匹配每个分支最新冻结事件。因此按 `AckedState/Id` 筛选时，历史确认只改变该分支的贡献。安装及 `UpdateFilter` 先复制完整内容并编译现有事件过滤计划，再原子重建；错误保留原过滤和统计。null 与空过滤均匹配所有。根及六个属性为只读，远端 Write 不可改统计或过滤；角色权限同时应用于根和属性。Filter 读回正文为独占副本，宿主修改原输入或客户端修改读回数组均不污染内部计划。

`MaximumAlarmSummaries` 默认 64，零禁用安装。`summary.Remove()` 只卸载自身原节点；根或父节点删除、同编号替代及停机使旧句柄永久失效并归还容量。汇总不创建线程、轮询器或隐藏订阅；未安装时不分配汇总目录或遍历额外来源。写入沿模型与条件共用协调锁，协议动态读和采样投影不可变视图。相同统计和过滤正文不分配新的汇总视图。严重程度索引只保存实际出现的键及引用数，避免为每个空汇总预分配两个千项表。

可执行例子 [SampleAlarmSummary.cs](../samples/TGateway.OpcUa.QuickStart/SampleAlarmSummary.cs) 经真实 TCP 解析标准属性、确认历史代次、更新严重程度过滤并验证正常后继：

```powershell
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart/TGateway.OpcUa.QuickStart.csproj -c Release -f net10.0 --no-restore -- alarm-summary-roundtrip opc.tcp://127.0.0.1:48537/alarm-summary
```

## 创建与评估

### 导入宿主权威状态

宿主已经完成告警判定、确认或恢复时，可用 `ImportState` 一次提交完整状态。`Time` 与 `ReceiveTime` 都必须是 UTC，分别表示业务发生时刻和宿主接收时刻；改变的品质、严重程度及注释使用业务来源时间，标准控制状态的转换时钟保持服务器时间。`SourceName` 是显示名，条件身份仍由安装时的 `NodeId` 决定。

```csharp
var snapshot = alarm.ImportState(new UaConditionUpdate
{
    Active = true, Acked = false, Retain = true,
    Time = businessTimeUtc, ReceiveTime = receivedTimeUtc,
    SourceName = "Pump A", Severity = 800, Quality = UaStatusCodes.Good,
    Message = new UaLocalizedText("Pressure exceeds the operating limit."),
    Comment = new UaLocalizedText("Detected by the host.")
});
```

单阶段确认时 `Confirmed` 保持真；需要独立复核的实例可显式提供宿主的 `Confirmed` 状态。例如重新告警可沿用已复核状态并重新要求确认，标准 `Confirm` 方法仍要求先确认。活动、未确认、未复核或当前锁存状态不能导入 `Retain=false`；历史分支仍按原确认状态完成，不受当前输入锁存控制。已确认且恢复正常但仍需宿主保留的状态，可以显式指定 `Retain=true`。禁用实例沿用标准的 `Retain=false` 和不投递行为，保留内部待处理状态。

空 `eventId` 参数表示宿主明确更新当前周期；新激活仍会为未完成的旧周期保留历史分支。处理迟到消息时，应传入宿主保存的原 `snapshot.EventId.Span`，SDK只更新该身份所属的原分支；已退休、已淘汰或其他实例的身份拒绝，历史分支不能重新激活。业务时间的大小不用于猜测消息归属。输入非法、容量不足或提交前取消时不会部分采纳该状态；提交后的事件继续使用标准刷新、确认和通知路径。

`OperationHandler` 可以把标准确认映射为宿主业务确认，但回调期间不能再次修改同一条件。将确认产生的业务通知加入宿主现有队列，在回调返回后再导入；不要在回调内等待一个需要同一条件锁的队列任务。`SourceName` 随原代次保存，后续标准确认仍保留该来源名称。

[SampleConditionImport.cs](../samples/TGateway.OpcUa.QuickStart/SampleConditionImport.cs) 提供完整TCP调用例：

```powershell
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart/TGateway.OpcUa.QuickStart.csproj -c Release -f net10.0 --no-restore -- condition-import-roundtrip opc.tcp://127.0.0.1:48545/condition-import
```

```csharp
await using var server = new UaServer("urn:example:condition-server");
var alarm = server.Conditions.Create(new UaConditionOptions
{
    NodeId = new UaNodeId("temperature-alarm", 1),
    Name = "TemperatureAlarm",
    EventType = UaNodeIds.ExclusiveLevelAlarmType,
    Limits = new UaAlarmLimits { High = 80, HighHigh = 100 },
    RequiresConfirmation = true,
    Severity = 700
});
var active = alarm.Evaluate(90, message: new UaLocalizedText("Temperature exceeds the high limit."));
```

`SetActive` 用于离散告警，`Evaluate` 用于限值、偏差及每秒变化率，`SetRetained` 用于普通条件，`BeginDialog` 用于对话。互斥告警选择一个状态，非互斥告警可以同时超过多个阈值；与阈值相等不激活。变化率第一次输入只建立基线，同一单调时刻的第二个输入拒绝且不改变原基线；偏差评估必须提供有限设定值。宿主负责采集真实输入，本库不创建额外设备轮询。

条件实例、字段、参数和方法一起提交地址空间事务。业务类型必须是存在且非抽象的 `ConditionType` 派生类型，来源可以是实际 Object 或 Variable；组成员必须指向实际 `AlarmGroupType` 对象。所有标准状态、属性、方法和 NodeId 均使用具名常量。

## 确认、复核与分支

```csharp
var methods = new UaConditionClient(client);
await methods.AcknowledgeAsync(conditionId, eventId, new UaLocalizedText("Operator acknowledged."), cancellationToken);
await methods.ConfirmAsync(conditionId, eventId, new UaLocalizedText("Operator confirmed."), cancellationToken);
await methods.ConditionRefresh2Async(subscriptionId, monitoredItemId, cancellationToken);
```

`client` 是已经激活 Session 的现有 `UaClient`；方法包装器借用其服务传输，不创建第二个 Session。方法返回前验证服务、逐方法、输入诊断和输出包络，错误保留准确协议状态。ByteString 参数在异步发送前取得独占副本。

一轮中保存的旧 EventId 仍指向原代次。重新激活前，尚未完成确认或复核的旧代次成为非空 BranchId 的历史分支；空 BranchId 始终代表当前状态。确认旧分支不修改当前注释、限值、严重程度或确认位。历史分支完成后释放全部 EventId 别名及容量；超出有界别名环的旧身份返回 `BadEventIdUnknown`。

禁用会报告 `EnabledState=false / Retain=false`；其后的宿主输入及搁置到期只更新内部状态。重新启用报告最新当前状态和仍需保留的历史分支。抑制、停用和搁置各自贡献 `SuppressedOrShelved`，清除一个原因不会覆盖另外两个。来源恢复正常即令 `Active=false`，独立的 `Latched=true` 继续要求保留。Reset 必须在非活动、已确认及按配置完成复核后才能清除锁存。单次搁置随真实 ActiveState 清除，不等待 Reset。

搁置方法的 ObjectId 必须是 `alarm.ShelvingStateId`。定时和单次模式可以按标准状态图互换，同模式重复申请返回 `BadConditionAlreadyShelved`。替换前先完整校验时长与注释，失败保持原状态、EventId 和期限；旧定时回调不能解除新模式。单个目录仅维护最近到期的一次 TimerX，采用单调时钟并强持有回调代次，不为每个条件创建定时器。

线上读取或监控 `ShelvingState/UnshelveTime` 按当前单调期限递减，到期先返回零；状态转换由TimerX或下一次条件目录访问推进。只在搁置变化时分配一次不可变期限，普通读取不扫描条件、不进入目录锁或产生事件。动态取值仍受节点静态位和角色检查，执行在节点值锁外，完成时复查删除、静态权限及会话角色；错误、范围和时标继续保持逐项语义。

## 重新告警、运行控制与状态元数据

### 声音、诊断与具体告警类型

`SystemOffNormalAlarmType`、`InstrumentDiagnosticAlarmType` 和 `SystemDiagnosticAlarmType` 接受宿主的 `SetActive` 输入。语义分类包括 Process、Maintenance、System、Safety、HighlyManagedAlarm、Training、Statistical 和 Testing；通过 `ConditionClassId`/`ConditionClassName` 发布，分类本身是抽象类型，不能当作条件实例创建。

`AudibleSound = new UaAlarmSound { Data = bytes, ListId = "plant", AgencyId = "host", VersionId = "v1" }` 安装时复制正文。`AudioDataType` 复用协议目录中源生成的 ByteString 别名，`AudioVariableType` 提供三个来源属性。`UpdateAudibleState(true, bytes)` 在允许声音的活动输入上替换正文并清除静音；省略正文保留原声音，显式空内存清除正文。相同正文且未静音时不产生新事件，关闭声音或非活动输入不会覆盖正文或静音状态。每份声音或证书正文最多一 MiB，来源文本各最多4096字符。事件冻结和节点公开读取分别取得必要副本，本地修改节点读回数组不能污染内部输入或旧事件。

证书到期告警通过 `UaConditionOptions.CertificateAlarm` 配置 `UaCertificateAlarmOptions`，其 `ExpirationDate` 为UTC时刻，`ExpirationLimit` 默认30天。宿主主动调用 `EvaluateCertificate()`；达到“到期减预告窗口”的准确时刻即激活。`UpdateCertificate` 完整校验并复制新证书、日期、类型及窗口后一起发布，旧事件保留原正文；更新本身不替代随后按新期限评估。驱动不解析此正文来决定证书信任，证书获取、信任策略和调用调度由宿主拥有。Local时刻转换为UTC，Unspecified按UTC解释，靠近最小日期的阈值饱和而不溢出。

`DiscrepancyAlarmType` 通过 `UaDiscrepancyAlarmOptions` 配置实际存在的目标变量、`ExpectedTime` 和非负绝对 `Tolerance`。宿主调用 `EvaluateDiscrepancy(actual, target)`；同一目标连续超出容差达到期限才激活，等于容差仍正常。恢复容差内或目标改变重新计时，零等待可以首次激活。等待使用服务器单调时钟；非法输入、类型不符或分支容量不足不会提交部分状态，正常后继可恢复。此类型的连续目标偏差与限值类型使用 `SetpointNode` 的偏差评估分别使用各自入口。

`OnDelay`/`OffDelay` 以标准 Double 毫秒读取，取值为零到一年。它们描述宿主采集策略，`SetActive` 立即提交宿主已经评估的状态；库不因这两个配置创建自动计时器。证书预告窗口和偏差等待期限同样限制在零到一年，偏差输入及容差必须有限。

Silence、Suppress/Unsuppress、Reset、RemoveFromService/PlaceInService 及其带注释重载分别报告 `AuditConditionSilenceEventType`、`AuditConditionSuppressionEventType`、`AuditConditionResetEventType` 和 `AuditConditionOutOfServiceEventType`。成功及参数错误均保留真实方法、状态码、AuditEntryId和应用身份，失败不会提交控制状态或注释。

可运行例子为 [SampleAlarmTypes.cs](../samples/TGateway.OpcUa.QuickStart/SampleAlarmTypes.cs)，用真实TCP进行静音、声音恢复、浏览和字段读取，再由宿主评估证书更换和设备恢复：

```powershell
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart/TGateway.OpcUa.QuickStart.csproj -c Release -f net10.0 --no-restore -- alarm-types-roundtrip opc.tcp://127.0.0.1:48529/alarm-types
```

例子的证书正文是用于说明所有权和传输的示例字节，生产宿主应提供实际受监测证书。偏差目标由例子安装的 `ActuatorTarget` 变量提供。此入口和既有三个告警例子均不启动 Gateway。

### 重新告警与审批

`ReAlarmTime` 表示宿主策略间隔，驱动不为它创建自动定时器。宿主按业务需要调用 `ProcessReAlarm()`，对活动且启用的当前代次重新报告、清除确认和静音、递增 Int16 的 `ReAlarmRepeatCount`。重新告警本身保留原复核位；随后每次 Acknowledge 都按 `RequiresConfirmation` 开启新的复核阶段。`ResetReAlarmRepeatCount()` 复位当前计数，不制造新事件；历史分支保留自己的计数，满值拒绝且没有状态副作用。`AudibleEnabled` 配置与 `SilenceState` 独立。

```csharp
var allowControl = false;
var controlled = server.Conditions.Create(new UaConditionOptions
{
    NodeId = new UaNodeId("controlled-alarm", 1),
    Name = "ControlledAlarm",
    ReAlarmTime = TimeSpan.FromMinutes(1),
    RequiresConfirmation = true,
    OperationHandler = (operation, token) => allowControl
        ? UaStatusCodes.Good : UaStatusCodes.BadUserAccessDenied
});
controlled.SetActive(true);
controlled.ProcessReAlarm();
allowControl = true;
```

`OperationHandler` 在参数、状态和方法执行资格核验后、实际变更前同步调用，须无阻塞。`StandardMethodId` 是标准声明身份，`Request.MethodId` 是实际解析到的实例方法身份。返回 Bad 原样否决；异常、取消、同条件重入写入、审批期间实例被删除或搁置到期都不能提交旧操作。回调可读取 `Current`，返回前再次校验原实例和状态。

两态变量提供 Name、Number、EffectiveDisplayName、TransitionTime、EffectiveTransitionTime、TrueState 和 FalseState，实际边沿才改变转换时刻。历史分支独立保存活动、确认和复核时刻；启禁、抑制、停用和静音属于实例共享状态。搁置和互斥限值机提供 CurrentState、LastTransition 的准确声明身份、编号、名称和时刻，以及 AvailableStates/AvailableTransitions。尚无声明转换或当前限值不活动时，实际变量返回 `BadStateNotActive`；普通报告不伪造最近转换。

## 动态告警组与抑制

```csharp
var group = server.Conditions.CreateGroup(new UaAlarmGroupOptions
{
    NodeId = new UaNodeId("maintenance-alarms", 1),
    Name = "MaintenanceAlarms",
    TypeDefinition = UaNodeIds.AlarmSuppressionGroupType
});
group.AddMember(controlled);
var maintenance = true;
using var suppression = new UaAlarmSuppressionEngine(server.Conditions);
suppression.RegisterSuppressionGroup(group, () => maintenance);
suppression.Evaluate();
group.RemoveMember(controlled.NodeId);
suppression.Evaluate();
```

组使用真实标准引用，`GetMemberIds()`、`GetGroupMemberships()`、标准 Browse 和源生成客户端 `GetGroupMembershipsAsync` 反映同一动态目录。普通组接受告警；抑制组还接受 Boolean 标量来源节点，使用 `AlarmSuppressionGroupMember` 子引用。`Groups` 配置只建立初始关系；类型化增删及标准节点管理更新均可继续修改。单组类型化预算为4096，返回数组独占，删除重建同 NodeId 不转移旧包装器的所有权。

规则由宿主显式 Evaluate，第一次即采纳当前来源。来源函数须同步无阻塞；先采样及准备全部成员，再合并提交，来源异常或采样中模型变化不会提交半次结果。多个组、多个引擎和人工抑制分别贡献有效 OR，切换来源而最终状态相同不产生假事件或重写转换时刻。注销、动态移除成员及 Dispose 只撤销本引擎自己的贡献。规则注册默认最多256组，可显式调整或设零。

首发组使用告警自己的标准对象：`master.FirstInGroup.AddMember(otherAlarm)` 后调用 `suppression.RegisterFirstInGroupAlarm(master)`。Evaluate 根据主告警真实 Active 更新 `FirstInGroupFlag`，抑制组中其他成员，主告警自身不因该规则被抑制；动态增删成员同样生效。

## 滑动窗口计数

```csharp
var tracker = new UaAlarmRateTracker(TimeSpan.FromMinutes(1), server.TimeProvider);
tracker.RecordActivation();
long countInWindow = tracker.CurrentAlarmRate;
long peakSinceReset = tracker.MaximumAlarmRate;
tracker.Reset();
```

这两个值是窗口中的激活数量，不能直接当作每秒值。普通记录沿单调时钟顺序追加，窗口起点包含该时刻，严格超出后才淘汰。显式 `RecordActivation(DateTime)` 支持乱序输入，录入时映射到相同单调轴；Unspecified 按 UTC 解释。`GetActivationsInWindow()` 交付独占列表。默认最多1048576条有效激活，超额明确拒绝，过期后可复用容量；Reset 同时清除窗口与峰值。此宿主工具与下面的标准自动指标分别提供滑动窗口和完整区间合同。

## 标准自动告警指标

```csharp
var metrics = server.Conditions.CreateMetrics(new UaAlarmMetricsOptions
{
    NodeId = new UaNodeId("plant-metrics", 1),
    Name = "PlantMetrics",
    ParentId = UaNodeIds.Server,
    Rate = 1
});
alarm.SetActive(true);
UaAlarmMetricsSnapshot snapshot = metrics.Current;
await new UaConditionClient(client).ResetMetricsAsync(metrics.NodeId, cancellationToken);
```

`UaAlarmMetrics` 安装真实 `AlarmMetricsType`、七项指标、UTC `StartTime`、三个嵌套 `Rate` 和标准/实例 `Reset`。`Rate` 是非零 UInt16 分钟数；`CurrentAlarmRate` 返回最近完整区间内的激活数量，区间内不随每次新激活变化。`MaximumAlarmRate` 是完整区间峰值，`AverageAlarmRate` 是自创建或 Reset 以来完整区间的均值，空区间也参与。没有完整区间时三者均为零；长时间空闲用算术跳过，不逐分钟建立记录或启动定时器。

`AlarmCount` 仅计启用告警的真实激活，不计重复报告、重新启用、模型范围变化或新装指标前的历史活动。`ExcludeFromAlarmRate` 由宿主标记已识别的干扰/抖动告警，只排除区间速率，仍保留总次数、持续时间和重新告警峰值。`MaximumReAlarmCount` 跟踪真实 `ProcessReAlarm` 次数的峰值。UInt32 计数饱和而不回绕。

父对象必须支持 `SubscribeToEvents`。Server 汇总全实例；其它父对象沿与事件订阅一致的真实 `HasEventSource`/`HasNotifier` 路由覆盖告警，多条路径或环不会重复。引用增删与通知能力变化重建范围基线，不能伪造一次激活。`MaximumActiveState` 和 `MaximumUnAck` 包含当前进行中的最大持续时间；历史分支确认只结束自身计时。禁用或离开范围结束该段计时，恢复从新基线开始。持续时间和周期使用单调时间，UTC 校时只影响后续观测时标；名义数据类型保持 `Duration`/`UtcTime`。

Reset 清零全部计数、周期和持续时间，更新 StartTime，并重新采纳当前活动/未确认基线；不确认、清除或重新报告真实告警。方法校验、角色权限、取消和 `AuditUpdateMethodEventType` 保留真实请求身份和逐项错误；告警本身的 `ResetAsync` 与指标的 `ResetMetricsAsync` 是两个源生成入口。

默认未安装指标时不分配指标目录、不解析额外来源图。服务器 `MaximumAlarmMetrics` 默认64，零禁用。根或父对象删除/替代会退役原指标并回收容量，旧句柄不能接管同编号替代对象；父对象临时取消订阅能力时读/Reset 返回 `BadNotSupported`。显式 `metrics.Remove()` 仅删除仍由本实例拥有的模型。可写条件与模型提交共用写入协调锁，防止提交回调和条件安装产生反向锁序；动态指标节点投影不可变视图，不进入该锁。

可运行例子 [SampleAlarmMetrics.cs](../samples/TGateway.OpcUa.QuickStart/SampleAlarmMetrics.cs) 经真实 TCP 浏览路径、读取计数/峰值/Rate、复位和正常后继。它在25秒期限内运行，尚未完成一分钟区间时准确返回零，完整周期边界另由可推进单调时钟用例验证：

```powershell
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart/TGateway.OpcUa.QuickStart.csproj -c Release -f net10.0 --no-restore -- alarm-metrics-roundtrip opc.tcp://127.0.0.1:48531/alarm-metrics
```

## 刷新与客户端缓存

监控 `UaNodeIds.Server` 的 `UaAttributeIds.EventNotifier`，Filter 使用 `UaConditionCache.CreateFilter()`。保留源生成的全部16个选择列和顺序，将实际 `EventNotificationList.Events` 交给 `cache.Apply(subscriptionId, notification)`。缓存以订阅、ClientHandle、ConditionId 和 BranchId 区分目标。

刷新 Start 至 End 之间构建独立候选，完整 End 才替换该目标的可见目录；未返回的旧项此时清除。Required、Overflow、序号缺口和中断不清空最后完整快照，调用 `Invalidate(subscriptionId)` 标记陈旧，再显式刷新。删除监控项后调用 `Forget(subscriptionId, clientHandle)` 释放目录和候选预算。不要为缓存另起第二个 Publish 消费者。

服务端刷新严格校验逻辑 Session、订阅和事件项所有权。首尾标记使用独立有界序列，容量一的普通环也不会丢失标记；where 子句只筛选保留条件正文。当前实现将刷新前已入队事件放在 Start 之前，批次提交后的实时事件放在 End 之后。刷新序列、游标和原 EventId 参与持久订阅检查点。

保留正文和版本在同一条件临界区捕获。目标授权及全部正文准备后，订阅提交无锁复查版本；中途普通报告、禁用、删除或重入授权改变了条件就丢弃准备并重新捕获。重试不同时持有目录锁和订阅锁；连续八次竞争返回`BadResourceUnavailable`，队列中只保留实际普通事件，未提交标记不占刷新预算。取消在提交前检查，后继同订阅仍可正常刷新。

## 按客户端过滤保留

创建条件时显式设置`SupportsFilteredRetain = true`。默认关闭；标准能力属性`UaNodeIds.ConditionTypeSupportsFilteredRetain`只位于`ConditionType`，实例不创建同名子节点。每个事件项按原条件实例和BranchId分别跟踪where匹配；同NodeId重建不能继承旧范围或原正文的权限。

例如客户端甲筛选`Severity >= 700`，客户端乙筛选全部条件：800的事件同时进入两个目录，降到600时甲收到同一原EventId的`Retain=false`，乙仍收到`Retain=true`，服务器原状态也保持保留。继续降到500不会向甲重复发送清除；升回800后可开始下一轮匹配。即使此前服务器事件已经是`Retain=false`，一次where匹配仍建立下一次退出的跟踪义务。当前和历史分支分别维护，退出时只复制字段目录，不改共享事件。

只修改select保留范围；修改where的标准二进制结构清除旧跟踪，非法修改不提交。单纯禁用监控模式保留最后范围，重新启用不补发暂停期间的瞬态事件。来源或原条件撤权、切换主体、删除监控项/订阅、条件最终移除和服务器停止按各自生命周期回收范围；排队及Republish仍复查原权限。条件移除还回收已终结历史分支的残留跟踪，不能因最终事件未获交付而永久占用容量。

`MaximumFilteredRetainEntries`默认65536、`MaximumFilteredRetainEntriesPerItem`默认4096，可显式设置为零。实时新增范围超预算报告标准`EventQueueOverflowEventType`，已有范围仍可退出；刷新先准备所有目标，完整核对总预算后一起替换，失败返回`BadResourceUnavailable`且不提交任何标记。范围和已排队的专属清除参与持久检查点；当前格式为3，损坏或超限恢复不污染活动预算，修正后可重试。未增加旧格式兼容。

`UaConditionEvent.Decode(notification)`可独立解码生成布局的实际条件事件，保留false事件和原EventId；控制标记交给`UaConditionCache`处理。缓存继续只消费真实事件，不推测过滤退出。

## 容量、权限与删除

`UaServer.MaximumConditions` 默认1024，`MaximumConditionBranches` 默认8192，`MaximumConditionEventIds` 默认1048576。后两者包括当前分支及全部历史分支，每次创建或分支前预留该分支完整别名预算；失败在输入、消息和严重程度变化前返回 `BadResourceUnavailable`。模型提交失败、分支确认完成及实例移除准确归还预留容量。

单条件默认最多32个历史分支、每分支128个 EventId；`UaConditionOptions` 可显式调整并受总预算约束。刷新另受 `UaSubscriptionOptions.MaximumConditionRefreshEvents` 控制。客户端缓存默认65536条状态及1024个事件目标，在途刷新候选也计入真实存活预算。

事件入队、Publish、Republish 和检查点恢复都复查来源、类型及原条件实例的权限。删除报告最终非保留状态；该清除事件保存原权限快照，重建相同 NodeId 的更宽权限对象不能放行旧正文。外部删除部分节点时，目录只移除仍属于原实例的节点，不删除替代对象；旧 `UaCondition` 引用始终失效。

启用 `UaServer.Auditing` 后，真实 TCP Call 的成功、重复操作、参数错误及授权拒绝按实际结果生成标准条件审计，保留 AuditEntryId、应用身份和输入输出。关闭审计不生成额外事件。

## 可运行例子

[SampleConditions](../samples/TGateway.OpcUa.QuickStart/SampleConditions.cs) 使用公开 API 完成真实 TCP 刷新、确认、复核、重新激活、宿主重新告警、运行控制否决、转换元数据和删除清除，所有等待共享调用方取消期限。

```powershell
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart/TGateway.OpcUa.QuickStart.csproj -c Release -f net10.0 --no-restore -- conditions-roundtrip opc.tcp://127.0.0.1:48497/conditions
```

成功输出：`PASS: condition refresh, generated methods, acknowledgement, confirmation, reactivation, host re-alarm, control veto, transition metadata and final removal over TCP.`

[SampleAlarmGroups](../samples/TGateway.OpcUa.QuickStart/SampleAlarmGroups.cs) 运行动态成员查询、抑制来源交接、首发标记、人工解除与规则合并，以及计数复位：

```powershell
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart/TGateway.OpcUa.QuickStart.csproj -c Release -f net10.0 --no-restore -- alarm-groups-roundtrip opc.tcp://127.0.0.1:48499/alarm-groups
```

[SampleFilteredRetain](../samples/TGateway.OpcUa.QuickStart/SampleFilteredRetain.cs)运行两个独立Session，核对标准能力、两轮进入/退出、原EventId、两个缓存隔离及不重复清除：

```powershell
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart/TGateway.OpcUa.QuickStart.csproj -c Release -f net10.0 --no-restore -- filtered-retain-roundtrip opc.tcp://127.0.0.1:48498/filtered-retain
```
