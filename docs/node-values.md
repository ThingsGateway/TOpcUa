# 原始 class 与 JsonNode 直接绑定

Server 可以直接用业务 class 或 JsonNode 初始化、更新真正的 UA 变量。结构值保存为带准确 DataType 和编码身份的 ExtensionObject；数值、文本、数组和矩阵保留各自类型。只有声明为 String 的字段才按字符串处理。

AddressSpace 是运行时核心。`UaDataTypeModel.Install` 将完整描述器闭包直接安装为 DataType、DataTypeDefinition、HasSubtype 和 HasEncoding 节点，整批事务提交。描述器可以来自源生成、代码、数据库或配置，这条路径不需要 NodeSet/XML。NodeSet 继续负责模型交换、导入和导出。

## 业务 class

项目同时引用运行时和生成器 analyzer，配置见[源生成](source-generation.md)。应用 class 标注 `UaDataType` 并设置 `GenerateClassBinding = true`，字段使用 `UaField`：

```csharp
/// <summary>应用直接持有的采样对象。</summary>
[UaDataType("urn:example:node-values", "s=Telemetry",
    BinaryEncodingId = "s=Telemetry.Binary", GenerateClassBinding = true,
    ModelNamespace = "MyApp.Models", ModelName = "TelemetryModel")]
public sealed class Telemetry
{
    /// <summary>完整UInt64序号。</summary>
    [UaField(0)]
    public ulong Sequence { get; set; }

    /// <summary>测量数组保留null和空值。</summary>
    [UaField(1)]
    public double[]? Samples { get; set; }
}
```

初始化和后继更新直接接收原始 `Telemetry`：

```csharp
await using var server = new UaServer();
var space = server.AddressSpace;
var ns = space.RegisterNamespace("urn:example:node-values");
var model = new MyApp.Models.TelemetryModel(space.TextEncodingContext.NamespaceUris);
UaDataTypeModel.Install(space, model.Descriptors);
var binding = model.CreateTelemetryClassBinding();
var id = new UaNodeId("CurrentTelemetry", ns);
var node = UaNode.CreateVariable(id, new(ns, "CurrentTelemetry"), new("设备采样"),
    new Telemetry { Sequence = ulong.MaxValue, Samples = new[] { 1.5, 2.5 } }, binding);
space.AddNode(node);
space.AddReference(UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, id);
node.UpdateValue(new Telemetry { Sequence = 42, Samples = Array.Empty<double>() }, binding);
```

生成器直接读取 Roslyn 确认的成员，运行时不扫描属性、不动态编译，也不经过 JSON 中转。`ProjectTelemetryClass` 提供同一静态投影，生成协议 Value 与 Encode/Decode 入口仍可使用。

支持继承前缀、字段重命名、嵌套已启用绑定的 class、枚举、数组和多维 CLR 数组。多维值保留真实形状。编码完成后节点拥有自己的快照，之后修改原对象或数组不会修改已发布值。单次调用期间宿主须保持源对象稳定，后续修改通过 `UpdateValue` 明确发布，不自动监听 CLR 属性变更。

可选引用字段设置 `PresenceMember = nameof(HasLabel)`，对应公开可读的 Boolean，区分缺失与存在的 null。可空数值未指定存在成员时由 HasValue 决定存在性。Union 设置 UInt32 `UnionSelectorMember`，零为空，一基编号对应字段顺序。未选分支和缺失可选字段的 getter 不执行；这些控制成员不作为独立线字段。

具体 class 的 getter 必须公开可读。私有、文件局部类型、任意 object、未启用的嵌套 class 或不能准确投影的占位字段产生 `TGUA002`，不输出部分模型。抽象父类只提供继承描述，根 class 值必须非 null。

## JsonNode / JsonObject

结构 JSON 明确使用同一模型，先注册描述器，再创建可复用绑定：

```csharp
var registry = new UaComplexTypeRegistry();
registry.Register(model.Descriptors);
var jsonBinding = UaJsonNodeValueBinding.Structure(
    registry, model.TelemetryDataTypeId, space.TextEncodingContext);
JsonNode? value = JsonNode.Parse("""{"Sequence":43,"Samples":[3.5,4.5]}""");
node.UpdateValue(value, jsonBinding);
```

`UaNode.CreateVariable(..., value, jsonBinding)` 同样直接初始化。字段名称大小写敏感；缺必填、未知字段、错误类型、溢出或多个 Union 分支都会失败。Optional 的缺失与显式 null 分开保存；Union 的空对象表示零分支，单一字段表示选中分支。绑定时须明确类型，null 和空数组不用于猜测声明。

内置值不需要结构注册表：

```csharp
var temperatures = UaJsonNodeValueBinding.BuiltIn(
    UaBuiltInType.Double, UaValueRanks.OneDimension);
var values = UaNode.CreateVariable(new UaNodeId("Temperatures", ns),
    new(ns, "Temperatures"), default, JsonNode.Parse("[21.5,22.0]"), temperatures);
values.UpdateValue(JsonNode.Parse("[23.5]"), temperatures);
```

内置标量/数组分派从唯一协议目录源生成，数组采用准确 CLR 元素存储。Int64/UInt64 接受完整 JSON 整数或标准十进制文本；拒绝数值截断、溢出及整数转浮点的精度丢失。解析后的浮点小数按目标 Float/Double 格式读取；特殊值使用标准 NaN、Infinity、-Infinity 文本。手工 DOM 与 JsonNode.Parse 两类边界分别验证。

矩阵使用 `{"Array":[1,2,3,4],"Dimensions":[2,2]}` 并固定 ValueRank，形状与元素数必须一致；null 保留声明秩，空矩阵保留零维度。NodeId、QualifiedName、ByteString、DateTime、LocalizedText、StatusCode 等采用既有[JSON协议表示](json-encoding.md)，例如 StatusCode 为 `{"Code":...}`，输出各自的实际 UA 存储。

## 读取本地化文本

事件消息等 `LocalizedText` 标量可以使用源生成的工厂和强类型读取入口：

```csharp
var message = UaVariant.FromLocalizedText(new UaLocalizedText("设备运行中"));
UaLocalizedText text = message.GetLocalizedText();
Console.WriteLine(text.Text);
```

无语言标签的标量直接保存文本引用，`GetLocalizedText()` 读取时不装箱。指定语言时保留文本和语言两项；缺失文本、空文本与空语言标签仍分别保留。`Value` 继续返回 `UaLocalizedText` 对象表示，适合通用处理；频繁读取已知类型时优先使用强类型入口。

## 更新和模型边界

服务端所有者可用 `AddressSpace.UpdateMetadata` 更新已安装的原节点，将数据类型、秩、维度和当前值一起提交，已有监控项继续绑定该实例：

```csharp
var status = server.AddressSpace.UpdateMetadata(node, new UaNodeMetadataUpdate
{
    BrowseName = new UaQualifiedName(ns, "Temperature"),
    DisplayName = new UaLocalizedText("温度"),
    Description = new UaLocalizedText("设备实时值"),
    DataType = UaNodeIds.Double,
    ValueRank = UaValueRanks.Scalar,
    ArrayDimensions = Array.Empty<uint>(),
    AccessLevel = AccessLevelType.CurrentRead
}, new UaDataValue(UaVariant.FromDouble(12.5)), cancellationToken);
if (status != UaStatusCodes.Good)
    throw new UaException(status, "The node metadata could not be updated.");
```

未提供的字段保持原状；`ArrayDimensions` 的空数组清除维度限制，空 `UaLocalizedText` 清除说明，当前值参数为 `null` 时保留原值。传入原节点实例，删除或同 NodeId 替换后返回 `BadNodeIdUnknown`。校验失败不提交；数组与当前值取得独立副本。这个服务端入口不改变客户端 `WriteMask`。正在等待的异步业务写入若遇到元数据改变，会失去旧声明的提交资格。

通过 `ValueReader` 或 `ContextValueReader` 从外部实时取值的节点，只允许更新展示和访问位；声明或当前值更新返回 `BadNotSupported`。这些节点的正文由供值者维护，不能通过修改内部缓存替代外部值。

完整示例为 [SampleNodeMetadata.cs](../samples/TGateway.OpcUa.QuickStart/SampleNodeMetadata.cs)，依次发布 Double 标量和 Int32 数组，保留同一监控项：

```powershell
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart -c Release -f net10.0 -- node-metadata-roundtrip opc.tcp://127.0.0.1:48551/metadata
```

转换完整成功后才发布。失败保留原值；提交时在节点锁内复核节点未退役、DataType 和 ValueRank。同 NodeId 的后继实例不会接收旧实例的迟到更新。已有 `UpdateValue(UaDataValue)` 仍保留其显式宿主入口合同。

JsonNode 绑定固定注册表描述器代次，清空或换代后旧绑定拒绝；源生成绑定固定构造时的真实命名空间目录。节点更新不自动安装另一模型。`UaDataTypeModel.Install` 是新增类型事务入口，身份碰撞完整拒绝；替换和卸载使用 AddressSpace 模型事务。

直接现代定义安装支持结构、OptionalStructure、Union、Int32 枚举、整数/结构 OptionSet 和标量别名。非 Int32 枚举的在线宽度发现需要 Binary 字典；OptionalStructure 与允许子类型字段的混合不能由现代 StructureType 准确表示，这两类输入返回 `BadNotSupported`。NodeSet/BSD 继续提供其原有布局能力。

`UaEncodingLimits` 限制递归、数组、字段字节与转换预算。自定义 `UaNodeValueBinding<T>` 委托须返回声明匹配、可变正文独占的完整 Variant，供其它明确的应用类型适配使用。

## 可运行例子

完整入口为[Telemetry](../samples/TGateway.OpcUa.QuickStart/Telemetry.cs)及[SampleNodeValues](../samples/TGateway.OpcUa.QuickStart/SampleNodeValues.cs)。关闭 JSON 反射后，通过真实 TCP 独立发现、读取和订阅结构值，并验证错误保持与后继恢复：

```powershell
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart -c Release -f net10.0 -- node-values-roundtrip opc.tcp://127.0.0.1:48549/values
```
