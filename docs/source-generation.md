# 业务模型源生成

Part 12 配置文件同样由静态声明生成：`schema/ConfigurationFile.xml` 提供104项具名身份、50个布局属性和八个完整方法合同，诊断 `TGUA071` 对缺失、冲突和非法输入整批拒绝。`UABinaryFileDataType` 及类型说明依赖由协议生成器提供 Binary/JSON/XML codec；示例持久日志也显式使用 System.Text.Json 源生成上下文，不开启 JSON 反射。用法见[配置文件](configuration-file.md)，标准合同由 `eng/verify_configuration_file.py` 独立核对冻结声明。

标准 WebApi 同样在编译期生成：28 路由完整目录、八路由 Sessionless 子集，以及各自的最小和详细 OpenAPI 文档共用协议模型。详细文档包含标准结构、枚举、继承字段和 Compact 内置形状，根服务通过组件引用确定类型；运行时只选择只读 UTF8 数据，宿主显式公开文档时复制一次，不执行 schema 反射或 JSON 裁剪。配置见 [WebApi](webapi.md) 和 [Sessionless](sessionless.md)。

业务 NodeSet2、BSD 和显式 C# 声明在编译时生成 URI 绑定类、不可变描述器、类型化字段、枚举和直接 Binary、JSON、XML codec。运行时不读取原始模型 XML，不扫描程序集，也不创建动态 CLR 类型。三个输入入口共享同一模型图校验和代码发射器，标准协议与业务模型也共用内置类型编码映射。

现有独立可运行示例为 [Validation](../samples/TGateway.OpcUa.Validation/SampleGeneratedModel.cs)，模型输入为 [Generated.NodeSet2.xml](../samples/TGateway.OpcUa.Validation/Generated.NodeSet2.xml)。示例启动真实 Foundation TCP Server，Client 读取 NamespaceArray 后绑定模型，读改写 `MeasurementValue`，并使用在线类型发现器核对相同正文。示例检查 UInt64 极值、可选字段缺失与显式 null、数组空与 null。

## 配置编译输入

消费者引用运行时库，并将生成器作为 analyzer 引用；NodeSet 仅参与编译：

```xml
<ItemGroup>
  <ProjectReference Include="../src/TGateway.OpcUa/TGateway.OpcUa.csproj" />
  <ProjectReference Include="../src/TGateway.OpcUa.Generators/TGateway.OpcUa.Generators.csproj"
                    OutputItemType="Analyzer" ReferenceOutputAssembly="false" />
  <CompilerVisibleItemMetadata Include="AdditionalFiles" MetadataName="UaModelNamespace" />
  <CompilerVisibleItemMetadata Include="AdditionalFiles" MetadataName="UaModelName" />
  <AdditionalFiles Include="Generated.NodeSet2.xml"
                   UaModelNamespace="MyApp.Models" UaModelName="PlantModel" />
</ItemGroup>
```

路径按消费者项目位置调整。默认命名空间为 `TGateway.OpcUa.Models`，默认类名为文件名去除 `.NodeSet2.xml`、替换非法文件名字符后加 `Model`。显式公开名称不会被静默改名；非法名称、成员冲突和错误模型统一产生构建错误 `TGUA002`，整批输入不输出部分模型。

## BSD 输入

BSD 提供线布局，NodeSet 提供 DataType、父类型和 Default Binary 的实际身份。两者必须一起加入编译；生成器不会根据文件顺序自动分配 NodeId：

```xml
<AdditionalFiles Include="Legacy.NodeSet2.xml"
                 UaModelNamespace="MyApp.Models" UaModelName="LegacyModel" />
<AdditionalFiles Include="Legacy.bsd" />
```

实际输入和完整 TCP 用例见 [Legacy.NodeSet2.xml](../samples/TGateway.OpcUa.Validation/Legacy.NodeSet2.xml)、[Legacy.bsd](../samples/TGateway.OpcUa.Validation/Legacy.bsd) 和 [SampleBinaryModel](../samples/TGateway.OpcUa.Validation/SampleBinaryModel.cs)。文件支持跨 URI 导入、普通结构继承、相邻 Int32 长度的一维数组、32 位存在掩码、连续一基 Union，以及有符号 8/16/32/64 位枚举。生成枚举保留原始宽度与未知数值。所有依赖文件须在同一次编译中提供；Import.Location 不读取本地文件或网络。

NodeSet Definition 与 BSD 同时声明一个类型时，字段身份、顺序、秩、存在位、Union 和枚举数值必须一致。BSD 的固定长度数组、任意 bit 布局、非小端、非连续 Union、无身份类型和 `IsOptionSet=true` 不会静默转换；当前返回 TGUA002。整数/结构 OptionSet 使用现代 NodeSet Definition。DTD、外部实体、重复声明、超量字符/类型/字段和过深 XML 同样拒绝，不输出半批模型。旧版 BSD 数值声明和标准枚举的当前边界。

## C# 声明输入

项目引用同一运行时库和 analyzer 后，C# 声明无需加入 AdditionalFiles：

```csharp
using TGateway.OpcUa;

namespace MyApp.Declarations;

/// <summary>
/// 编译期测量模型声明，业务读写使用 PlantModel.MeasurementValue。
/// </summary>
[UaDataType("urn:example:plant", "s=Measurement", Name = "Measurement",
    BinaryEncodingId = "s=Measurement.Binary", ModelName = "PlantModel",
    ModelNamespace = "MyApp.Models")]
public sealed class MeasurementSchema
{
    /// <summary>
    /// 完整 UInt64 序号。
    /// </summary>
    [UaField(0)]
    public ulong Sequence { get; set; }

    /// <summary>
    /// 数组保留 null 与空值。
    /// </summary>
    [UaField(1)]
    public double[]? Samples { get; set; }

    /// <summary>
    /// 存在位与 null 文本分别保存。
    /// </summary>
    [UaField(2, IsOptional = true)]
    public string? Label { get; set; }
}
```

声明类用于描述协议，默认读写使用生成的 `MyApp.Models.PlantModel.MeasurementValue`。其字段、`HasLabel`、`EncodeMeasurement`、`DecodeMeasurement`、`DeepClone` 与 `ContentEquals` 入口与 NodeSet 输入相同。需要直接使用原始业务class时设置 `GenerateClassBinding = true`，生成 `CreateMeasurementClassBinding` 和 `ProjectMeasurementClass`，可直接交给 `UaNode.CreateVariable` / `UpdateValue`；完整class、JsonNode及不经过XML安装类型的用法见[直接节点绑定](node-values.md)。特性构造函数、属性访问器和用户初始化代码不会在生成器中执行。

`UaDataType` 的 URI 与本地 `i=/s=/g=/b=` 身份显式提供，不能带会话 ns 前缀；零或空标识在非标准 URI 中仍然有效。`ModelName` 缺省为 `UaGeneratedModel`，`ModelNamespace` 缺省为声明所在 CLR 命名空间，顶层全局声明使用 `TGateway.OpcUa.Models`。同一绑定类的类型名必须唯一；不同绑定类可以共享 URI，但不能重复定义同一类型或节点身份。

公共实例字段或属性逐项标注 `UaField`。Order 从当前声明的零开始连续编号，源码顺序和文件位置不影响线顺序；C# 父类型的字段先于当前层，partial 另一文件的字段变更和删除也会更新输出。静态、私有、索引器或编译器背后字段上的标注会拒绝；未标注的公共实例数据也产生 TGUA002。

普通 CLR 数组推导实际秩，生成的多维值使用 `UaMatrix`；直接声明 `UaMatrix` 时同时指定 `DataType` 或 `BuiltInType` 与至少为2的 `ValueRank`。`byte[]` 缺省表示 ByteString，`BuiltInType = UaBuiltInType.Byte` 将其声明为 Byte 数组；`byte[][]` 表示 ByteString 数组。StatusCode 与 XmlElement 分别通过显式 BuiltInType 区分 UInt32 和 String。可空值类型须显式设置 IsOptional；可空引用注解不自动增加存在位。Union 通过 `Kind = UaTypeKind.Union` 声明，字段 Order 决定一基选择器；显式 OptionalStructure 需要至少一个可选字段，空存在掩码布局仍由 BSD 表达。

普通枚举支持 sbyte/short/int/long，保留数值别名与未知值。`UaEnumValue` 提供 Name、DisplayName、DisplayLocale、Description、DescriptionLocale，null、空及仅有 Locale 的元数据分别保留。`Kind = UaTypeKind.IntegerOptionSet` 使用 byte/ushort/uint/ulong，成员值是位索引；`Kind = UaTypeKind.OptionSet` 使用 int 位索引并显式提供 BinaryEncodingId，生成结构字节串及具名位访问。输入的位索引枚举带 Flags 时拒绝，生成的整数位集合才使用真实 Flags 掩码。标量别名以 `Kind = UaTypeKind.ScalarAlias` 和内置 `StorageType` 声明。

跨 C# 类型的字段和父类从其特性解析 URI 身份。引用仅存在于 NodeSet/BSD 的类型时，字段使用 `DataTypeId` 和可选 NamespaceUri；父类型使用 `BaseDataTypeId` 和可选 BaseNamespaceUri，缺省 URI 为当前数据类型 URI。`UaStructureValue` 或 `UaExtensionObject` 可作为结构字段声明占位，生成值会引用实际所属模型的具体类型；允许子类型时设置 AllowSubtypes。所有依赖须位于同一次编译输入，缺失或冲突使整批不输出。

可运行的 C# 输入见 [CSharpMeasurement](../samples/TGateway.OpcUa.Validation/CSharpMeasurement.cs)，真实 TCP 读改写与独立在线发现见 [SampleCSharpModel](../samples/TGateway.OpcUa.Validation/SampleCSharpModel.cs)。

## 绑定与直接编解码

以下代码对应 Generated.NodeSet2.xml 并将绑定类命名为 PlantModel；C# 声明的生成字段以其自身声明为准。`namespaceUris` 必须来自当前连接的真实 NamespaceArray，不能直接沿用源索引：

```csharp
var model = new PlantModel(namespaceUris);
var value = new PlantModel.MeasurementValue
{
    Sequence = ulong.MaxValue,
    Reading = 42.5,
    Samples = Array.Empty<double>(),
    Features = new PlantModel.FeaturesValue(),
    HasLabel = true,
    Label = null
};
var extension = model.EncodeMeasurement(value);
var decoded = model.DecodeMeasurement(extension);
decoded.Reading = 43.5;
var written = model.EncodeMeasurement(decoded);
```

用 `written` 构造 ExtensionObject Variant 并调用 Client Write。`HasLabel=false` 表示字段缺失，`HasLabel=true` 且 `Label=null` 表示存在的 null。Union 生成独立的 `<Type>Selection` 枚举和 `Selection` 属性，零分支为 `None`；枚举字段保留未声明的 Int32 数值。

`EncodeMeasurement` 返回拥有独立正文数组的 ExtensionObject。已拥有输出缓冲的消费者可直接调用 `PlantModel.WriteMeasurementBody(ref writer, value)`；对应 `ReadMeasurementBody(ref reader)` 与外层共享深度、数组、分配和消息预算。独立 `DecodeMeasurement` 还检查编码身份、正文存在和尾部；嵌入式正文调用方在完成整个消息后负责 `reader.EnsureEnd()`。

模型提供 `MeasurementDataTypeId` 和 `MeasurementBinaryEncodingId` 等具名身份，二者不能互换。重连后重新读取 URI 表并建立新绑定实例；静态正文 codec 不缓存会话索引。

## 描述器与跨文件依赖

已知模型也可使用同一批生成的描述器：

```csharp
var registry = new UaComplexTypeRegistry();
registry.Register(model.Descriptors);
var runtimeValue = registry.Decode(extension);
```

跨文件继承和字段依赖须把全部 NodeSet 输入放入同一次编译。继承字段在构建时展平；外部内联结构直接引用所属生成类的 CLR 类型与 codec。多个模型的描述器按完整依赖闭包一批注册。URI 相同的类型身份、重复编码和冲突公开名称在构建时拒绝，不能靠 AdditionalFiles 顺序覆盖。

需要独立替换或移除模型时，使用命名模型事务，调用方显式声明 URI 和版本：

```csharp
registry.InstallModels(new[]
{
    new UaComplexTypeModel("urn:example:plant", "1.0", model.Descriptors)
});
var versions = registry.GetModels();
registry.RemoveModels(new[] { "urn:example:plant" });
```

此处 URI 必须与这一组描述器的 NamespaceUri 相同；跨 URI 的描述器分别构造模型，并在同一次 InstallModels 调用提交完整闭包。同 URI 的多个生成绑定类可合并描述器后提交。单模型最多10000个具体类型，注册表另有总类型预算。抽象声明已在构建时展平，不虚构独立执行计划。

相同 URI 再次提交表示显式替换，不根据版本字符串判断升级或降级。重新创建受影响模型的绑定实例，在同一批次替换全部必需字段消费者；直接及传递依赖仍使用旧描述器时拒绝。URI、版本、类型与编码索引只发布一次，失败保留原目录，正在执行的编解码完成于旧快照。替换后的旧值在 Encode/DeepClone/ContentEquals 上按描述器身份拒绝；明确复用同一个不可变描述器的纯版本元数据更新不会改变其值合同。

RemoveModels 不隐式级联删除其它模型；存在必需字段依赖、未知 URI 或重复输入时整批失败。Register 的匿名类型保持原所有权，不能被命名模型抢占；Clear 及装载器的整体 Invalidate 会清空全部类型和模型。会话 URI 索引变化时必须重新绑定并提交整个相关闭包。示例见[SampleModelLifecycle](../samples/TGateway.OpcUa.Validation/SampleModelLifecycle.cs)。这是类型注册表事务；地址空间节点事务、自动 ModelChange 和重连集成仍需独立实现。

固定秩一维数组使用实际元素类型；多维结构字段使用 `UaMatrix`，元素数组仍必须与声明类型一致。ByteString 数组保留每个元素的 null/空状态。递归结构使用可空引用承载，但必填内联结构的 null 会在编码时拒绝；可选结构必须由存在位明确省略。

## OptionSet 与值操作

整数型 OptionSet 生成对应 Byte/UInt16/UInt32/UInt64 存储的 `[Flags]` 枚举；NodeSet 成员的 Value 是位索引，生成成员才换算为掩码。未知位和 UInt64 最高位按原值保留。结构型 OptionSet 生成 `<Type>Value` 的 `Value`、`ValidBits` 两个 ByteString，以及 `<Type>Bit` 位索引枚举，两个字段各自的 null、空值和长度独立保存。

以下为 Validation 的实际生成类型：

```csharp
var features = new ValidationModel.FeaturesValue();
features.SetBit(ValidationModel.FeaturesBit.Extended, true);
bool? state = features.GetBit(ValidationModel.FeaturesBit.Extended);
features.SetBit(ValidationModel.FeaturesBit.Extended, null);
var copy = features.DeepClone();
bool equal = features.ContentEquals(copy);
```

`GetBit` 对无效位返回 null；设置 true/false 同时设置有效位，设置 null 只清有效位，原 Value 字节保持。按需增长在配额检查之后进行，两个字段意外共享数组时解除别名。动态结构可用 `UaOptionSetBits.GetBit/SetBit(value, memberName, ...)` 与 `GetSetFieldNames`；直接 ByteString 操作也可按位索引调用。整数 flags 使用普通具名位运算。

每个生成结构提供 `DeepClone(limits)` 与 `ContentEquals(other, limits)`。深复制直接访问 CLR 字段，复制可变数组、嵌套结构、矩阵、ByteString、未知 ExtensionObject、Variant/DataValue 和诊断链，不经过编码往返。可选存在位、Union 分支和有效字段决定逻辑内容；缺失字段和休眠分支不保留无效的隐藏值。null、空和缺失保持区别；浮点沿用数值 Equals 语义，NaN 相等、正负零相等，原始浮点位在复制中保留。

跨模型静态入口如 `ValidationModel.CloneMeasurementValue(ref context, value)` 与 `EqualMeasurementValue(ref context, left, right)` 共享 `UaValueOperationContext`；嵌套结构和内置包装不重置深度或累计复制/遍历预算，循环值明确失败。每次公开便捷入口创建自己的操作预算；手动组合入口的调用方负责本次上下文的生命周期。值对象原有的 CLR 引用相等语义没有改成内容相等。

## 导出在线发现的模型

发现器可以捕获同一代已完成装载的依赖闭包和 URI 目录，导出为下一次编译的 NodeSet2 输入：

```csharp
using var loader = new UaComplexTypeLoader(client);
await loader.LoadAsync(dataTypeId, cancellationToken);
var modelBytes = loader.ExportNodeSet(cancellationToken: cancellationToken);
await File.WriteAllBytesAsync("Plant.NodeSet2.xml", modelBytes, cancellationToken);
```

将这个文件加入上面的 AdditionalFiles 配置后重新编译。导出不会在当前进程创建新 CLR 类型。`UaNodeSetExporter.Export(descriptors, namespaceUris)` 也可接受调用方明确拥有的完整描述器闭包。`registry.GetDescriptors()` 返回独立只读目录，失效后旧目录仍可查看，旧结构值仍不能写入新代次注册表。

导出保留四种 NodeId、URI 表、Binary/XML 编码、字段顺序、秩、存在位、Union、子类型字段及枚举本地化文本。已声明父类型的描述器保留父身份、继承字段前缀和抽象状态；NodeSet 只写自身字段，并通过标准 `Model.XmlSchemaUri` 保留各层 XML 命名空间。未提供父元数据的手工计划沿用完整字段列表，不能静默丢弃不同 schema URI 的父字段。缺父类、字段前缀冲突与继承环均拒绝。模型版本与完整地址空间不由类型导出伪造。非 Int32 枚举的独立 NodeSet 表达仍明确拒绝，使用下述完整包。

包含旧版非 Int32 枚举时使用完整模型包：

```csharp
var package = loader.ExportBinaryModel(cancellationToken: cancellationToken);
var index = 0;
foreach (var document in package.NodeSets.Values)
{
    await File.WriteAllBytesAsync($"Export{index++}.NodeSet2.xml", document.ToArray(), cancellationToken);
}
index = 0;
foreach (var document in package.Dictionaries.Values)
{
    await File.WriteAllBytesAsync($"Export{index++}.bsd", document.ToArray(), cancellationToken);
}
```

将输出的全部 NodeSet 和 BSD 加入 AdditionalFiles。目录键是实际 URI，输出文件名由消费者决定；不同 URI 的同名类型位于不同生成类。`UaBinaryModelExporter.Export(descriptors, namespaceUris)` 是相同的离线入口。每份正文归包持有，API 返回只读内存视图。

模型包用 BSD 保存可表达的字段布局和枚举宽度；普通枚举的 BSD 声明只包含一个没有 Name/Value 的 EnumeratedValue。完整符号名、Int64 值、DisplayName、Description 和各自 Locale 放在标准 EnumValues 属性的 EnumField 正文中，值别名按成员顺序保留。EnumField 是 EnumValueType 的标准子类型；在线发现也优先使用其 Name，而非显示文本。

必须将整包一起供源生成消费。单独调用 `UaBinarySchema.Parse` 读取导出的 BSD 能恢复线布局和宽度，但不包含具名枚举元数据。这样的拆分使导出文件符合冻结的 NodeSet/BSD XSD，避免把 signed 负值或 Int64 极值写入参考 BSD 中有类型冲突的 Value 属性。

矩阵、子类型字段、两种 OptionSet、带继承字段的可选掩码，以及无法完整保留父链的 BSD 布局均保留现代 Definition；完全由现代类型组成的包不需要 BSD 文件。自动生成的长度、存在位、选择器和 EnumValues 节点身份会避开 Binary/XML 和业务身份。所有文件累计遵守一次 MaxMessageLength 输出预算，包含 UTF-8 和 XML 转义；失败或取消不返回部分包。

## 运行与当前边界

在项目根目录执行：

```powershell
python eng/verify.py samples --sample Validation
```

此入口运行 net10.0，错误返回非零。

当前输入支持 NodeSet2、BSD、C# 声明及保留继承元数据的模型包导出。两种 OptionSet、直接 clone/equality、注册表模型事务、URI 重绑和真实 Client 会话代次失效可按当前模型使用。标准与业务模型共用 Compact/Verbose/RawData，生成 `EncodeXJson/DecodeXJson`，动态目录提供 `EncodeJson/DecodeJson`；RawData 的具体根采用明确元数据，抽象边界继续保留身份。XML 同样生成 `EncodeXXml/DecodeXXml` 和静态正文 codec，可在 `UaTextEncodingContext.xmlModelCodecs` 注册绑定类或动态目录，供标准服务、Variant/DataValue 与 Binary/XML 转换使用。三种来源的独立 TCP 示例已包含 XML，具体合同、准确 XML 编码节点及字典边界见[XML 编码](xml-encoding.md)。
