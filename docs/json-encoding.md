# UA JSON 编码

`UaJsonEncoding`、`UaJsonWriter` 与 `UaJsonReader` 实现 Part 6 v105 的 Compact、Verbose、RawData 内置值、标准协议结构和业务模型。标准类型和服务从 `ProtocolSchema.xml` 生成专用 codec、DataType 分派及 Binary 身份映射；NodeSet2/BSD/C# 共用业务语义图生成直接字段 JSON codec，动态模型使用固定代次的描述器目录。运行时不扫描程序集、不调用反射序列化器。

当前范围包含全部合法 Variant 标量/数组、扁平矩阵、DataValue、DiagnosticInfo、标准结构继承、标准服务消息及 ExtensionObject，以及生成和动态业务结构的字段编解码。支持三种编码模式及显式元数据读取。TCP 使用 UA Binary；JSON 网络传输见 [HTTPS Compact JSON](https-json.md) 和 [WebSocket](websocket.md)。

## 使用

```csharp
var context = new UaTextEncodingContext(
    new[] { UaBinarySchema.UaNamespaceUri, "urn:plant:model" });
var matrix = new UaVariant(UaBuiltInType.UInt64,
    new ulong[] { 0, 1, 2, ulong.MaxValue }, true, new[] { 2, 2 });
byte[] bytes = UaJsonEncoding.EncodeVariant(matrix, context);
UaVariant restored = UaJsonEncoding.DecodeVariant(bytes, context);
```

正文使用 `UaType` / `Value` / `Dimensions`。Int64/UInt64 采用十进制字符串，避免浮点精度损失。NodeId、ExpandedNodeId 和 QualifiedName 使用当前固定 URI 目录。Variant 的 null 数组编码成空数组；标准与业务结构的普通 null 数组按 Compact 省略，显式空数组保留 `[]`。业务可选字段和 Union 分支的 null 数组、空数组分别保留，见下文。空 LocalizedText 字段按 JSON 规则归一，不承诺 Binary 存在位的逐位保真。

`UaJsonWriter` 应通过 `using` 释放；释放会清零并归还临时缓冲。`GetEncodedBytes()` 每次返回独占的完整数组，调用方可以修改或长期保留，后续编码和释放 writer 均不影响已返回的结果。

## 编码模式与元数据

`UaJsonEncodingOptions` 是不可变 record，预设可共享，通过 `with` 创建自己的规则。`UaJsonWriter`、通用编码方法、生成的 `EncodeXJson` 和动态 `EncodeJson` 均接受末尾 `options` 参数；所有递归使用同一 writer。

| 模式 | 普通null/默认字段 | 枚举/状态 | 控制制品 | 具体根身份 |
| --- | --- | --- | --- | --- |
| Compact（缺省） | 省略；显式空数组保留 | 数值枚举、只写Code | 可选EncodingMask、Union SwitchField | 保留UaTypeId |
| Verbose | 保留 | 枚举名称加数值、状态Code及可用Symbol | 按字段存在性恢复 | 保留UaTypeId |
| RawData | 同Verbose | 同Verbose | 按字段存在性恢复 | 具体根省略UaTypeId，DataValue省略自身UaType |

抽象 `Variant`、标准及注册业务 `ExtensionObject` 在RawData中仍携带 `UaType` / `UaTypeId`。`DataValue` 中的嵌套Variant和ExtensionObject也保留自身身份。未知文本正文保留原字节，不因模式切换删除其中的制品。整数OptionSet使用真实内置整数合同，普通枚举名称通过源生成或固定元数据查找；无精确名称的未知值或位组合只写完整数值字符串。Int64/UInt64枚举不缩窄为Int32。

```csharp
byte[] verbose = UaJsonEncoding.EncodeVariant(matrix, context,
    options: UaJsonEncodingOptions.Verbose with { Indented = true });
byte[] raw = UaJsonEncoding.EncodeDataValue(new UaDataValue(matrix), context,
    options: UaJsonEncodingOptions.RawData);
UaDataValue restoredRaw = UaJsonEncoding.DecodeDataValue(raw,
    UaBuiltInType.UInt64, isArray: true, context: context);

byte[] rawModel = model.EncodeMeasurementJson(reading, context,
    options: UaJsonEncodingOptions.RawData);
var modelCopy = model.DecodeMeasurementJson(rawModel, context, requireTypeId: false);
var dynamicCopy = registry.DecodeJson(model.MeasurementDataTypeId, rawModel,
    context, requireTypeId: false);
```

具体标准结构可通过 `UaJsonEncoding.DecodeMessage(bytes, UaNodeIds.Range, context)` 指定DataType元数据。业务根默认仍要求身份，只有显式 `requireTypeId: false` 才允许缺失；已有错误身份始终拒绝。DataValue元数据包含准确内置类型和数组形状，不能从裸JSON数值猜测Int32/UInt32/UInt64，也不能从null判断标量或数组。标准服务内含无类型DataValue时，仅知道服务类型不足以恢复每个节点的值类型；调用方必须在读取这些值的边界提供其元数据，通用无元数据服务解码不会猜测成功。

`ForceNamespaceUri = false` 使用当前目录索引；跨会话保存仍应采用默认URI形式。`IgnoreNullValues` 和 `IgnoreDefaultValues` 分别控制普通字段，任一启用都会省略普通null；可选存在值和选中Union分支始终保留。`IgnoreUnionSwitchField`、`IgnoreOptionalFieldEncodingMask` 控制相应制品，RawData强制省略；即使不写SwitchField仍检查非法选择器。`OmitStatusCodeSymbol` 不改变完整Code和信息位，Good始终为 `{}`，未知标准目录外状态不猜测Symbol。缩进、名称提示及符号的实际字节仍计入同一消息和UTF8配额。

需要在自描述值中省略可空类型的默认正文时，显式开启 `OmitDefaultVariantValues`。它默认为 `false`，与普通结构字段的两个省略开关分别配置：

```csharp
var options = UaJsonEncodingOptions.Verbose with
{
    EnumerationAsNumber = true,
    OmitDefaultVariantValues = true
};
var emptyGuid = new UaVariant(UaBuiltInType.Guid, Guid.Empty);
byte[] json = UaJsonEncoding.EncodeVariant(emptyGuid, options: options);
// {"UaType":14}
```

该选项保留 `UaType`，省略空字符串引用、空字节串引用、空XML引用、最小日期、空GUID、空节点身份、空限定名和空本地化文本的 `Value`。空字符串与零长度字节串仍有正文；数值零、`false`、Good状态和显式空DataValue也保留正文。数组始终保留 `Value` 和原维度，Variant数组内部的每个元素分别应用同一规则。标准结构、源生成业务结构、动态结构和嵌套DataValue共享本次写入器选项。

具体裸值通过 `UaJsonWriter` 对应的类型方法写入：开启该选项时 `WriteGuid(Guid.Empty)` 输出 `null`，`WriteDateTime(default)` 仍输出 `"0001-01-01T00:00:00Z"`。未知扩展对象中的 `UaType`、`Value` 可以是业务字段，始终原样保留。完整示例：

```powershell
python eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart -c Release -f net10.0 -- json-defaults
```

标准消息使用相同对象内的 `UaTypeId` 与结构字段，身份是 DataType，而非 BinaryEncoding 节点：

```csharp
var request = new ReadRequest
{
    RequestHeader = new RequestHeader { RequestHandle = 7 },
    TimestampsToReturn = TimestampsToReturn.Both,
    NodesToRead = new[]
    {
        new ReadValueId
        {
            NodeId = new UaNodeId("Counter", 1),
            AttributeId = UaAttributeIds.Value
        }
    }
};
byte[] json = UaJsonEncoding.EncodeMessage(request, context);
var copy = (ReadRequest)UaJsonEncoding.DecodeMessage(json, context);
```

也可以用 `UaJsonProtocolCodec.WriteReadRequest` / `ReadReadRequest` 处理外部已知类型的结构正文；写入时 `includeTypeId` 控制是否包含类型身份。完整可运行入口见[SampleJsonCodec](../samples/TGateway.OpcUa.Validation/SampleJsonCodec.cs)，运行方法见[Validation README](../samples/TGateway.OpcUa.Validation/README.md)。

## 业务模型

三种声明输入均生成 `EncodeXJson` / `DecodeXJson` 和 `WriteXJsonBody` / `ReadXJsonBody`。以 Validation 示例的 `ValidationModel.MeasurementValue` 为例：

```csharp
var model = new ValidationModel(namespaceUris);
var context = new UaTextEncodingContext(namespaceUris);
byte[] json = model.EncodeMeasurementJson(reading, context);
ValidationModel.MeasurementValue copy = model.DecodeMeasurementJson(json, context);

var registry = new UaComplexTypeRegistry();
registry.Register(model.Descriptors);
UaStructureValue dynamicValue = registry.DecodeJson(model.MeasurementDataTypeId, json, context);
byte[] dynamicJson = registry.EncodeJson(dynamicValue, context);
```

`namespaceUris` 是本次连接的完整 NamespaceArray；模型绑定和文本上下文必须一致。生成入口逐项核对完整绑定目录，动态入口核对根及实际字段依赖的 URI。Compact/Verbose根对象必须携带正确的数据类型 `UaTypeId`，不能使用 BinaryEncoding 节点。RawData具体根按上节的显式元数据入口读取。正文入口适合嵌入已有结构，不强制重复根身份；嵌套结构若显式提供 `UaTypeId`，仍须匹配字段声明。

静态业务 JSON 直接访问生成属性，不经过 `UaStructureValue`、反射或 Binary 往返。动态入口从开始到结束固定同一注册表快照，根和每个非空嵌套值都必须使用该代描述器；同编号旧代值也会拒绝。动态数组由内置源生成分派创建准确 CLR 存储，结构数组使用 `UaStructureValue[]`。

Compact可选结构使用 `EncodingMask`，Union 使用 `SwitchField`；Verbose/RawData省略这两个制品。选中可选字段或 Union 分支时，即使值为 null、空数组或零也写出；未选中字段不出现。读取允许任意字段顺序；没有控制字段时可以从实际字段推导。掩码声明存在、正文省略默认字段时，恢复存在状态和默认值。未置位却携带字段、未知掩码位、未知选择器和多个 Union 分支明确失败。`UaTypeId`、`UaEncoding`、`UaBody` 及实际使用的控制字段保留名不能被业务字段遮蔽。

业务结构矩阵使用 `{"Dimensions":[2,2],"Array":[1,2,3,4]}`，与 Variant 的扁平 `Value` / `Dimensions` 信封分别处理。维度可晚于 Array；读取借用切片后沿用同一分配与深度状态。声明秩、维度乘积和实际元素数必须一致，零维度只允许空元素数组，不能隐藏其它维度超额。地址空间数据编码选择的集成继续实施。

通用 ExtensionObject、Variant、DataValue 和标准服务的业务值使用显式模型注册：

```csharp
var generatedContext = new UaTextEncodingContext(namespaceUris,
    modelCodecs: new IUaJsonModelCodec[] { model });
var discoveredContext = new UaTextEncodingContext(namespaceUris,
    modelCodecs: new IUaJsonModelCodec[] { registry });
var variant = new UaVariant(UaBuiltInType.ExtensionObject,
    model.EncodeMeasurement(reading));
byte[] inlineJson = UaJsonEncoding.EncodeVariant(variant, generatedContext);
UaVariant restored = UaJsonEncoding.DecodeVariant(inlineJson, discoveredContext);
```

三个业务输入生成的绑定类与 `UaComplexTypeRegistry` 实现 `IUaJsonModelCodec`。上下文在构造时捕获描述器和两个身份索引；跨模型闭包可注册多个绑定类，目录不自动扫描或发现。重复类型、编码、两种身份交叉碰撞、标准身份和 URI 不匹配均拒绝。动态模型替换/移除后，原上下文明确拒绝旧描述器；重新构造上下文后才采用新布局。直接字段 JSON 仍直接访问属性；持有 Binary 正文的 ExtensionObject 转换包含一次 Binary 解码，以及反向编码和最终独占正文副本。

JSON 的内联 null 结构可以独立保存；转为 Binary 时，按照其线格式和官方编码器行为写出默认结构字段。此归一适用于标量、结构数组和结构矩阵元素，外层可选存在位仍保留，null 数组继续使用 null 数组长度。静态与动态 Binary 默认路径直接写字段，不创建临时默认结构；必填递归没有有限正文时受结构深度配额拒绝。未知 JSON 原样重放只校验语法和身份，即使后来注册模型也不自动改写所保留的字节。

NodeSet2、BSD、C# 的真实线上发现和 JSON 互读分别见 [SampleGeneratedModel](../samples/TGateway.OpcUa.Validation/SampleGeneratedModel.cs)、[SampleBinaryModel](../samples/TGateway.OpcUa.Validation/SampleBinaryModel.cs)、[SampleCSharpModel](../samples/TGateway.OpcUa.Validation/SampleCSharpModel.cs)。

## 身份、所有权与限制

已知 Binary ExtensionObject 经静态 codec 解开，写成带 DataType 身份的内联结构；反向读取恢复独占 Binary 正文，供现有标准模型 API 消费。未知 Binary/XML 正文使用 `UaEncoding` / `UaBody` 信封保留。未知内联 JSON 保存完整独占 UTF8 对象及其数据类型身份，`Encoding` 为 `UaExtensionObjectEncodings.Json`；这个值是本库的文本保存标记，不能写入 UA Binary 的编码字节。`UaMessageEncoding.DecodeExtension` 对此返回 null，不伪造已知类型成功。

输入只在同步读取期间借用；返回字符串、数组、矩阵维度及保留正文均不借用输入缓冲。所有切片共享累计分配预算与实际外层深度。整体消息、UTF8 字符串、解码后 ByteString、数组元素数、矩阵乘积和嵌套分别受 `UaEncodingLimits` 控制。累计预算是协议载荷的近似托管成本，并非运行进程的完整堆峰值；池容量、对象头和编码器内部缓冲仍需最终性能计量。

完整消息预检所有对象的重复字段，包括未知字段、数组内对象及转义别名。预检以池化索引保留当前活动对象的字段，对象结束即复用槽位，不建立 DOM 或逐字段字符串。随后结构 codec 顺序读取，按声明类型分配准确 CLR 数组；数组先计数再物化，类型晚于 Value 时借用切片后再解码。日期带偏移时转换为对应 UTC 时间点，省略偏移时固定按 UTC 解释。

该实现包含必要的预检、数组计数和已知正文 Binary/JSON 转换成本。最终性能必须覆盖这些完整路径、未知正文与拒绝路径，不能仅比较标量数值写入。
