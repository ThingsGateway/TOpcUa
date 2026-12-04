# 标准服务器状态与实际能力

独立`UaServer`安装标准`Server/ServerStatus`、嵌套`BuildInfo`、`ServiceLevel`、实际`ServerCapabilities`和`OperationLimits`。两个变量类型、字段布局及直接投影在编译期生成；运行时不反射属性、不解析模型，也不增加后台任务。全部标准身份使用具名常量，并独立对照冻结标准目录。

## 配置与生命周期

```csharp
await using var server = new UaServer("urn:example:plant")
{
    MaximumSessions = 64,
    Information = new UaServerInformation
    {
        ProductUri = "urn:example:product",
        ManufacturerName = "Example",
        ProductName = "Plant OPC UA Server",
        SoftwareVersion = "1.2.3",
        BuildNumber = "release-42",
        BuildDate = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)
    }
};
await server.StartAsync("opc.tcp://127.0.0.1:4840/plant");
server.ServerStatus.ServiceLevel = 200;
ServerStatusDataType status = server.ServerStatus.Current;
```

`Information`是启动前固定的不可变配置，与标准构建信息、GetEndpoints/FindServers及默认发现注册共用。产品URI必须绝对，产品名不可空白，构建日期必须为UTC。默认版本`0.1.0-dev`、构建日期`DateTime.UnixEpoch`；宿主应填入真实发布元数据，不以启动时间冒充构建日期。

构造不调用注入的TimeProvider。未成功监听时为Shutdown、UTC最小StartTime及零ServiceLevel；监听成功后一次发布Running和真实启动时间。失败或取消不留下启动时间，重复启动被拒绝且不重写时间。关闭开始即发布Shutdown，再排空资源。CurrentTime每次观察所属时钟；墙钟回拨不重写StartTime或BuildDate。

ServiceLevel运行时默认255，可信宿主可调0～255，停止后始终为零；它不替代宿主健康判断。标准变量在线只读。未安排延迟停机时SecondsTillShutdown为零、ShutdownReason为空。完整状态、构建信息及编码正文独占，修改返回值不污染后继读取。

## 标准图与能力

ServerStatus通过HasComponent连接Server，六个状态字段和六个BuildInfo子字段使用标准实例身份。ServerStatusType和BuildInfoType保留各自声明身份、数据类型及类型定义，可Browse并翻译完整路径。ServiceLevel为Server的只读属性。完整结构沿已有源生成Binary编码，标量直接投影并使用已有无装箱工厂，不因读取一个字段创建整份结构。

| 能力 | 实际来源和语义 |
| --- | --- |
| MaxSessions | MaximumSessions，包含保留的离线会话 |
| MaxSubscriptions/PerSession | UaSubscriptionOptions的全局与单会话预算 |
| MaxMonitoredItems/PerSubscription | 全局与单订阅预算，不能互相绕过 |
| MaxMonitoredItemsQueueSize | MaximumQueueSize，超额请求按真实上限修订 |
| MinSupportedSampleRate | 共享调度的MinimumInterval，ms |
| MaxArrayLength/StringLength/ByteStringLength | 实际默认编码预算；字符串按UTF-8字节计 |
| MaxBrowseContinuationPoints | 与连接实际准入共用具名预算 |
| MaxHistoryContinuationPoints | 无provider为零，否则取历史配置 |
| MaxQueryContinuationPoints | 为零；当前无查询引擎，不代表已支持Query |
| MaxSelectClauseParameters/MaxWhereClauseParameters | 与事件字段和过滤元素真实预算共用来源 |
| OperationLimits | 12个只读UInt32；零表示不另设逐服务操作上限，编码/消息/全局配额仍执行 |
| ServerProfileArray/LocaleIdArray | 空认证Profile与en-US；返回独占数组，不虚报未取得的认证 |

动态时间使用普通订阅和共享采样。显示最新值可用100ms采样、QueueSize=1；保留全部采样须按发布与背压设置队列并处理Overflow。首次例子的20ms采样/100ms发布/两项队列产生真实Overflow，失败记录保留，后继明确采用最新值语义，品质断言未放宽。

## 可运行例子

```powershell
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart -c Release -f net10.0 -- server-model-roundtrip opc.tcp://127.0.0.1:48547/server-model
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart -c Release -f net10.0 -- server-model-roundtrip opc.tcp://127.0.0.1:48547/server-model
```

[SampleServerModel.cs](../samples/TGateway.OpcUa.QuickStart/SampleServerModel.cs)真实翻译嵌套路径、读取完整状态/产品/实际容量、发布动态时间、拒绝状态写入，关闭后核对Shutdown。全程不启动Gateway。
