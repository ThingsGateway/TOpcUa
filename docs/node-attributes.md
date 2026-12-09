# 节点属性、模型声明与采样能力

当前独立服务器支持按 `WriteMask`、静态 `UserWriteMask` 和当前角色权限在线修改以下标量元数据。属性写入整项校验后发布独占快照，错误不会修改原属性；默认节点没有元数据写权限。

| 属性 | 节点类别 | 标准类型及实际作用 |
| --- | --- | --- |
| `AccessLevel`、`UserAccessLevel` | Variable | Byte，数值读写、品质、来源时标及历史能力；用户位与总体位求交 |
| `MinimumSamplingInterval` | Variable | Double，毫秒；`-1` 未知，`0` 连续，其余有限正数；创建、修改和实际采样共同约束 |
| `IsAbstract` | ObjectType、VariableType、ReferenceType、DataType | Boolean，影响新实例和引用准入；已有实例保持原身份 |
| `Symmetric`、`InverseName` | ReferenceType | Boolean、LocalizedText，引用方向仍由显式引用描述保留 |
| `Executable`、`UserExecutable` | Method | Boolean，修改绑定方法的实际执行开关，不能只改变客户端读回值 |

这些属性要求 `PermissionType.WriteAttribute` 及各自同名 `AttributeWriteMask` 位。`RolePermissions`、`Historizing` 等已有属性的专属权限见[授权配置](authorization.md)。元数据不接受 IndexRange、数组、错误标准类型、附带品质或时标。访问位保留位、NaN、无穷和未知值以外的负间隔被拒绝。

模型属性后继已支持以下线上修改，均保留角色、服务器掩码及用户掩码校验：

| 属性 | 节点类别 | 标准类型及实际作用 |
| --- | --- | --- |
| `BrowseName`、`DisplayName` | 全部节点 | QualifiedName、LocalizedText；改名后Browse/Translate使用新名称，NodeId及引用保留；限定名使用已登记命名空间且不能为空 |
| `ContainsNoLoops` | View | Boolean宿主声明；浏览仍保留环去重保护 |
| `EventNotifier` | Object、View | Byte；分别控制事件订阅、历史读和历史写，禁止保留位 |
| `AccessLevelEx` | Variable | UInt32；支持已有七个低访问位，与AccessLevel共用同一真实能力；高扩展位返回BadNotSupported且不部分提交 |
| `DataType`、`ValueRank`、`ArrayDimensions` | Variable、VariableType | NodeId、Int32、UInt32数组；验证当前值、父声明及已有子类型和实例，不允许扩大父约束；空维度数组解除本节点额外限制 |
| `DataTypeDefinition` | DataType | 标准StructureDefinition或EnumDefinition扩展对象；验证父链、编码身份、字段、继承前缀、已有派生定义和位集合宽度 |
| `Value` | VariableType | 按类型声明校验默认值并深复制；要求WriteAttribute及ValueForVariableType两层掩码，不接受IndexRange或服务器时标；品质和来源时标不存入默认值 |

具体结构和枚举不能清除必需定义；抽象类型可用Null或空ExtensionObject清除，保留派生结构依赖时拒绝清除。结构字段使用确定的标量或1～32维数组秩，可选字段最多32个；变量声明仍允许标准Any等动态秩。枚举保留Int32全部值及同值别名。整数OptionSet使用Byte/UInt16/UInt32/UInt64，成员值为位索引；结构OptionSet允许0～Int32.MaxValue位索引元数据，不按最大索引分配位数组。位集合重复位、负值及宽度外索引拒绝。

模型声明修改在模型锁内提交，成功写推进ModelVersion并发送标准ModelChange；拒绝不推进版本。定义和声明的成功写报告DataTypeChanged。写入相同值当前也按成功模型更新处理。已有装载器需要通过UaPublishStream.WatchModelChanges订阅失效，或显式失效后重新发现；单次Write响应不会跨客户端主动清空缓存。

DataTypeDefinition写入不自动迁移或重新编码已存储的不透明ExtensionObject正文。宿主更换不兼容模型时必须安排值/provider迁移，或使用完整模型替换事务；宿主可信UpdateValue的类型与所有权责任保持有效。AccessLevelEx高扩展语义、标准NodeVersion以及其它未完能力继续实施。

## 用法

以下片段用于已启动的独立 `UaServer` 与已激活的 `UaClient`，无需 TGateway 宿主。实际 TCP 用例见 [NodeAttributeWriteTests.cs](../tests/TGateway.OpcUa.Tests/NodeAttributeWriteTests.cs)。

```csharp
var signal = new UaNodeId("Temperature", 1);
const AttributeWriteMask attributes = AttributeWriteMask.AccessLevel
    | AttributeWriteMask.UserAccessLevel | AttributeWriteMask.MinimumSamplingInterval;
server.AddressSpace.AddNode(new UaNode(signal, NodeClass.Variable,
    new UaQualifiedName(1, "Temperature"), new UaLocalizedText("温度"),
    UaNodeIds.Double, new UaDataValue(UaVariant.FromDouble(21.5)), writable: true,
    options: new UaNodeOptions
    {
        WriteMask = (uint)attributes,
        UserWriteMask = (uint)attributes,
        MinimumSamplingInterval = 25
    }));

var response = await client.WriteAsync(new WriteRequest
{
    NodesToWrite = new[]
    {
        new WriteValue
        {
            NodeId = signal,
            AttributeId = UaAttributeIds.UserAccessLevel,
            Value = new UaDataValue(UaVariant.FromByte((byte)AccessLevelType.CurrentRead))
        }
    }
});
if (response.Results![0] != UaStatusCodes.Good)
    throw new UaException(response.Results[0], "The attribute write failed.");
```

写入后数值写请求返回 `BadUserAccessDenied`，原温度保留。将用户位恢复为 `CurrentRead | CurrentWrite` 后，同一会话可以继续写值。配置了角色表时仍须授予独立的 `WriteAttribute`；`Write` 只允许写数值。

采样请求先按服务器调度粒度向上修订，再服从节点下界。例如默认10ms粒度下，节点25ms能力对应至少30ms修订间隔。运行时调高节点下界后，已有监控项的实际采样也服从当前能力；客户端可修改监控项以取得新的修订结果。节点能力超过服务器上限时，Value监控创建或修改返回 `BadOutOfRange`，失败修改保留旧句柄、队列及监控项。非Value属性和事件不套用变量下界。

收回 `CurrentRead` 会退休已排队数据，交付相应错误状态；已发送缓存的重传也重新检查当前访问位，拒绝后删除缓存。恢复读取能力后重新采集当前值，不复活被拒绝正文。历史初值及工程量范围依赖也检查对应静态能力。

撤回SubscribeToEvents会退休已排队事件和重传，恢复后只接纳新事件。撤回HistoryRead会拒绝新开读、在途打开/页面及续点交付，同时释放快照；旧续点在恢复后仍失效。HistoryWrite独立控制更新和删除，不妨碍合法读取。

服务端所有者可通过 `UaAddressSpace.UpdateMetadata` 原位更新 Object 或 View 的事件能力，保留节点与已有监控项。`EventNotifier` 省略时保持原值，零值清除全部事件能力；无效位或错误节点类别使整次更新失败，其他字段也不提交。这个入口不改变客户端的 `WriteMask`。

```csharp
if (server.AddressSpace.TryGetNode(UaNodeIds.Server, out var serverNode))
{
    var status = server.AddressSpace.UpdateMetadata(serverNode!, new UaNodeMetadataUpdate
    {
        EventNotifier = EventNotifierType.SubscribeToEvents | EventNotifierType.HistoryRead
    });
    if (status != UaStatusCodes.Good)
        throw new UaException(status, "The event metadata update failed.");
}
```

历史能力位声明允许执行的操作，实际历史数据仍由已配置的 `HistoryStore` 提供。

```powershell
python eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart/TGateway.OpcUa.QuickStart.csproj -c Release -f net10.0 -- attributes-roundtrip opc.tcp://127.0.0.1:48493/attributes
```

示例通过公开Write、Read、Translate及复杂类型发现API验证改名、显示名、声明、拒绝原子性和恢复，最后用独立期望字节核对新Double字段正文。它使用显式None策略的回环端点；角色和加密用户名例子另见授权文档。
