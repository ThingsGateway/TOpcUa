# NodeVersion

`NodeVersion` 是显式安装的可选属性。驱动只识别标准限定浏览名 `0:NodeVersion`、Variable、标量 String（含其子类型）、PropertyType（含其子类型），并且必须通过 HasProperty（含子引用类型）连接到实际所有者。属性自身的 NodeId 可以使用应用命名空间；应用命名空间中的同名浏览字段、数组、错误类型和普通组件不会被当作版本属性。

地址空间不为没有此属性的节点创建计数器或索引。图变化在已有模型锁中查找当前属性，属性移除、替换、改名和声明变化立即生效；暂存图不会改写共享的实时节点。计数在属性自己的值锁内完成，使用不带符号的十进制文本；外部版本仍是不透明字符串，客户端只能比较相等性。遇到非计数文本或计数溢出时建立新的非空版本，不承诺客户端可解析、排序或计算差值。

`ApplyUpdate` 完整提交后，每个实际受影响且仍存在的节点推进一次。多个引用变化合并到同一节点，失败、取消、无净图差异不推进版本。直接引用管理只推进实际改变的方向，重复引用、未删除的引用、保留目标引用的节点删除不产生假变化，自引用只推进一次。远程引用只更新本地拥有的一侧。

通过 Write 服务修改 DataType、ValueRank、ArrayDimensions 或 DataTypeDefinition 时，只有成功且声明内容真的改变才推进所属节点的版本；普通 Value 更新及失败写入不推进。原有声明写的模型事件合同仍保留。外部成功写入标准版本属性时保留原文，并产生一次 BaseModelChange 刷新事件；重复写入同一文本也保留该事件语义。类型、权限失败不消费模型代次、不排队事件。已脱离所有者的属性按普通值处理。

属性声明本身不会使库自动创建隐藏订阅。监控版本 Value 使用现有 CreateMonitoredItems，监控类型目录失效使用 `UaPublishStream.CreateModelChangeFilter()` 和 `WatchModelChanges`。两者可以位于同一个会话和订阅。

## 使用示例

```csharp
var typeVersion = new UaNodeId("MotorType.NodeVersion", 1);
server.AddressSpace.AddNode(new UaNode(typeVersion, NodeClass.Variable,
    new UaQualifiedName(0, "NodeVersion"), new UaLocalizedText("NodeVersion"),
    UaNodeIds.String, new UaDataValue(new UaVariant(UaBuiltInType.String, "1")),
    typeDefinition: UaNodeIds.PropertyType));
server.AddressSpace.AddReference(motorType, UaNodeIds.HasProperty, typeVersion);
```

完整可运行入口为 [SampleModelChanges.cs](../samples/TGateway.OpcUa.QuickStart/SampleModelChanges.cs)。在项目根目录执行：

```powershell
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart/TGateway.OpcUa.QuickStart.csproj -c Release -f net10.0 -- roundtrip opc.tcp://127.0.0.1:48450/node-version
```

示例安装标准属性，通过真实 Call 事务替换 Int32/Int64 模型并重新连接属性，随后经 TCP 读取并比较版本，同时验证 ModelChange 使装载器重新发现布局、旧描述器的值被拒绝。输出必须包含：

```text
PASS: NodeVersion changed with the committed model; the client compared opaque strings.
```
