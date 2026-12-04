# XML 编码与数据编码选择

`UaXmlEncoding` 提供独立的标准结构／服务、Variant 和 DataValue XML 入口。291 个标准结构及内置分派由冻结声明直接源生成，不使用 `XmlSerializer`、反射业务调用或动态代码。所有标准 XML 编码节点由 `UaXmlEncodingIds` 具名发布，不能用 Binary 节点的数值差推测 XML 节点。新增标准目录、可选字段和空 Union 的规则见[标准类型](standard-types.md)。

```csharp
var value = new UaVariant(UaBuiltInType.UInt64,
    new[] { 0UL, 1UL, 2UL, ulong.MaxValue }, true, new[] { 2, 2 });
byte[] xml = UaXmlEncoding.EncodeVariant(value);
UaVariant decoded = UaXmlEncoding.DecodeVariant(xml);

var model = new Argument { Name = "Input", DataType = UaNodeIds.UInt64,
    ValueRank = UaValueRanks.Scalar };
UaExtensionObject extension = UaXmlEncoding.EncodeExtension(model);
// extension.EncodingId 为 UaXmlEncodingIds.Argument。
var restored = (Argument)UaMessageEncoding.DecodeExtension(extension)!;
```

XML 根和字段按完整命名空间名称匹配。标准 URI 为 `UaXmlNames.TypesNamespace`；前缀不同不改变身份。字符串保留内部空白，null 使用 `xsi:nil`；显式空数组、null 数组、缺失 DataValue.Value 和存在的空 Variant 分别保存。Guid 使用 `String` 子字段，NodeId 使用 `Identifier`，品质使用 `Code`。UInt64/Int64 不经过浮点表示，浮点采用 XML Schema 的 `INF`、`-INF`、`NaN` 词法，矩阵使用 `Matrix/Dimensions/Elements`。

已知标准 Binary 扩展写入 XML 时使用对应 XML 编码节点并直接生成字段；已知 XML 扩展读取后归一为准确 Binary 正文。未知 Binary/XML 保留真实编码身份与独占正文；XML 节点的展开名称及命名空间保留，词法引号／前缀声明位置可能规范化，不承诺未知 XML 原字节重放。原始 Binary 线上未知 XML 未经转换时继续原字节保存。`DecodeExtension` 的可选 `context` 用于含自定义 NodeId 的 XML 字段。

```csharp
var result = await client.ReadAsync(new ReadRequest
{
    TimestampsToReturn = TimestampsToReturn.Both,
    NodesToRead = new[]
    {
        new ReadValueId
        {
            NodeId = variableId,
            AttributeId = UaAttributeIds.Value,
            DataEncoding = new UaQualifiedName(0, UaXmlNames.DefaultXml)
        }
    }
}, cancellationToken);
```

Read 的显式编码按冻结官方实现支持 `Default Binary`、`Default XML`。`Default JSON` 返回 `BadDataEncodingInvalid`；JSON 文本 codec 继续使用独立 API。默认读取、空值及已存目标编码正文直接返回；需要转换时只创建结果快照，保留品质、源时标、皮秒、数组和范围裁剪后的矩阵。未知的相反编码返回 `BadDataEncodingUnsupported`，坏的已知正文返回 `BadTypeMismatch`，批次其它项继续执行。`UaAddressSpace.TextEncodingContext` 按当前 namespace/server 目录建立并缓存只读快照，新增 URI 后重新建立，已有快照不变。

消息实际字节包含转义、base64 和命名空间声明；字符串按实际 UTF-8、字节串按原始字节数限制。元素包装、数组、未知正文及未知字段全部计入真实深度。DTD 与外部实体禁用，读取根后必须恰好结束。模型、字符串、数组增长与转换的独占副本共用累计分配预算。XML 的数组增长及词法器缓冲成本将纳入最终全量性能，不据当前实现宣称比官方更快或内存更低。

业务 NodeSet2/BSD/C# 与 Binary、JSON 共用编译期语义图，生成直接 XML 字段 codec。`Default XML` 必须显式声明 `HasEncoding`，C# 声明使用 `UaDataType.XmlEncodingId`；只有正文调用时不要求扩展对象编码节点。`Model.XmlSchemaUri` 和 `UaDataType.XmlNamespaceUri` 指定 XML 根的 schema URI；它可以不同于节点模型 URI。父结构字段保留原声明层的 schema URI，派生字段使用本层 URI。描述器保留 `BaseDataTypeId`、`InheritedFieldCount` 和 `IsAbstract`，NodeSet 导出和重新源生成保留这些合同；抽象类型只提供元数据，不可创建具体值。

```csharp
var model = new ValidationModel(namespaceUris);
var context = new UaTextEncodingContext(namespaceUris);
byte[] body = model.EncodeMeasurementXml(reading, context);
var typed = model.DecodeMeasurementXml(body, context);

var registry = new UaComplexTypeRegistry();
registry.Register(model.Descriptors);
UaStructureValue dynamicValue = registry.DecodeXml(model.MeasurementDataTypeId, body, context);
byte[] dynamicBody = registry.EncodeXml(dynamicValue, context);
```

可选字段保留 `EncodingMask` 和实际存在状态，Union 保留 `SwitchField` 以及唯一分支；重复控制字段、冲突掩码、缺失已声明分支、越界和多分支均拒绝。枚举保存静态符号及完整存储宽度，数组和矩阵保留 nil、空与独占维度。源码调用生成的 `WriteXxxXmlBody`、`ReadXxxXmlBody`，运行时不重新读取原始 NodeSet 或 BSD。

通用 Variant、DataValue、标准服务及 Binary/XML 转换需要显式注册同代 XML codec：

```csharp
var registered = new UaTextEncodingContext(namespaceUris,
    xmlModelCodecs: new IUaXmlModelCodec[] { model });
UaExtensionObject binary = model.EncodeMeasurement(reading);
UaExtensionObject xmlExtension = UaXmlEncoding.ConvertExtension(
    binary, (byte)UaExtensionObjectEncodings.Xml, registered);
UaExtensionObject restoredBinary = UaXmlEncoding.ConvertExtension(
    xmlExtension, (byte)UaExtensionObjectEncodings.Binary, registered);

server.AddressSpace.SetXmlModelCodecs(new IUaXmlModelCodec[] { model });
```

动态注册使用 `IUaXmlModelCodec[] { registry }`。上下文固定注册时的完整命名空间及描述器代次；模型失效或会话映射变化后重新绑定和注册。服务端注册列表归地址空间独占，错误替换不会改变旧上下文；添加 namespace 后也要重新绑定生成模型。转换输出使用准确 XML 编码 ID；读取已注册 XML 后归一为准确 Binary 编码，不能把 XML ID 标记成 Binary 正文。

XML 类型字典提供离线声明读取、整份正文和单项声明导出，以及在线分页目录与描述绑定：

```csharp
UaXmlTypeDictionary schema = UaXmlTypeDictionary.Parse(schemaBytes);
byte[] original = schema.GetSchema()!;
byte[]? declaration = schema.GetSchema("Measurement");

using var loader = new UaComplexTypeLoader(client);
IReadOnlyList<UaXmlDictionary> dictionaries = await loader.LoadXmlDictionariesAsync(cancellationToken);
```

每份字典通过 `Schema.Imports` 保存 URI 和惰性位置，通过 `GetSchema(descriptionId)` 提取声明。字典合同与冻结官方远端读取路径一致：有界解析 XSD 声明，保留导入／包含／重定义信息，不编译远端 XSD，也不打开 `schemaLocation`。它不从任意 XSD 推断 Binary 布局或动态 CLR 类型；未知业务字段仍通过 DataTypeDefinition 或 Binary 字典发现。在线现代结构沿 XML 编码的 HasDescription 读取字典真实 `targetNamespace`；未公布描述链时采用模型 URI。类型系统缺失／空目录返回空集合，坏字典／描述、失效与取消不返回部分目录。
