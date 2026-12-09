# 标准类型与源生成目录

标准声明从冻结提交 `d6fa31bd32b222888396264408e3563f395b2603` 的数据文件整理。`UA Core Services.xml` 为 1.05.03，`StandardTypes.xml`／`BuiltInTypes.xml` 为 1.05.07；字段、数据类型／编码身份、父链及抽象状态与该提交的标准 NodeSet 逐项核对。只提取数据，未导入官方 C# 实现。

当前输入包含 291 个结构／服务消息、54 个枚举／位集合、37 个别名和 23 个其余内置身份，共 405 项。逐项清单 [standard-type-inventory.json](baseline/standard-type-inventory.json) 包含全部 497 项来源记录：Core 的 281 项、BuiltInTypes 的 32 项和 StandardTypes 的 184 项。StandardTypes 中 91 项非 Part 14 声明及 1 项共享依赖纳入当前 Client／ComplexTypes／Server 闭包；其余 92 项独立 PubSub 扩展逐项列出排除理由。共享的 `PubSubConfigurationRefMask` 保留，不能仅凭名字含 PubSub 排除字段依赖。

别名使用其线存储 CLR 类型，例如 `UriString`／`SemanticVersionString` 使用字符串，`Image`／各图像格式使用 ByteString；它们仍有独立的标准数据类型身份。`BaseDataType` 和抽象数值字段使用 Variant，`DecimalDataType` 使用有符号 Int16 Scale 和任意长度 ByteString。标准 Decimal 另由 `UaDecimal` 的专用源生成 codec 处理，使用自身扩展身份及无内层长度的整数正文；不能把两者混为同一 DTO，也不能缩窄成 CLR decimal 或 Double，见[任意精度 Decimal](decimal.md)。

服务端在构造时安装这份输入中标准 NodeSet 实际包含的 228 个类型节点，并发布相应 `DataTypeDefinition`、父链、Binary／XML 编码节点。服务内部结构不虚构为标准地址空间节点。该目录补齐类型发现，完整 namespace0 的标准对象、属性、方法、权限和行为仍继续实现。

调用点使用具名目录：

```csharp
var dataTypeId = new UaNodeId(UaDataTypeIds.TrustListDataType);
var binaryEncodingId = new UaNodeId(UaBinaryEncodingIds.TrustListDataType);
var xmlEncodingId = UaXmlEncodingIds.TrustListDataType;

var trustList = new TrustListDataType
{
    SpecifiedLists = (uint)TrustListMasks.TrustedCertificates,
    TrustedCertificates = new[] { certificate.RawData }
};
var binary = UaMessageEncoding.EncodeExtension(trustList);
var json = UaJsonEncoding.EncodeMessage(trustList);
var xml = UaXmlEncoding.EncodeMessage(trustList);
```

## 解析节点文本

`UaNodeId.Parse` 接受 `ns=N;i=...`、`s=...`、`g=...` 和 `b=...`。格式错误抛出 `UaNodeIdParseException`，它继承 `FormatException`，可通过 `Error` 区分缺少标识、非法命名空间、未知标识类型以及无效的数值、GUID 或 Base64 正文：

```csharp
try
{
    var nodeId = UaNodeId.Parse("ns=2;i=42");
    Console.WriteLine(nodeId);
}
catch (UaNodeIdParseException exception)
{
    Console.WriteLine(exception.Error);
}
```

业务错误映射使用 `Error`，无需匹配异常消息。`null` 参数仍抛出 `ArgumentNullException`；空文本对应 `IdentifierMissing`。带 `nsu=` 的文本需要用具有命名空间目录的 `UaTextEncodingContext.ParseNodeId` 解析，直接传给 `UaNodeId.Parse` 会返回 `NamespaceUriNotSupported`。

## 发送标准模型

`UaExtensionObject.FromModel` 保存实现 `IUaEncodable` 的标准源生成模型，Binary 编码时直接写入发送缓冲。调用方须在发送完成前保持模型、嵌套模型和数组内容稳定：

```csharp
var argument = new Argument
{
    Name = "Setpoint",
    DataType = UaNodeIds.Double,
    ValueRank = UaValueRanks.Scalar
};
var extension = UaExtensionObject.FromModel(argument);
var value = new UaVariant(UaBuiltInType.ExtensionObject, extension);
```

将 `value` 用于 Write 或其它服务请求时，等待该次客户端调用完成后再修改 `argument`。未读取正文时，同一个扩展值每次编码都会读取模型的当前内容。首次访问 `extension.Body` 会创建并固定独占二进制快照，随后模型修改不再影响此扩展值；浅复制共享该数组，修改公开数组会影响后续编码。相等性、哈希、文本编码、复制和存活配额统计需要正文时也可能触发快照。

需要在构造时就与原模型分离，或需要显式指定快照编码配额时，使用 `UaMessageEncoding.EncodeExtension(argument, limits)`。`FromModel` 的发送由当前编码器配额约束；直接读取 `Body` 使用缺省编码配额。动态或业务命名空间模型继续通过其绑定模型和注册表入口编码。

`LogRecord` 的可选字段由 `HasEventType`、`HasSourceNode`、`HasSourceName`、`HasTraceContext` 和 `HasAdditionalData` 独立控制。标记为 false 时忽略属性中的残留内容；标记为 true 时保留默认值、null 或空数组，不能通过值是否为 null 推断存在位：

```csharp
var log = new LogRecord
{
    Time = DateTime.UtcNow,
    Severity = 100,
    HasSourceName = true,
    SourceName = null,
    HasAdditionalData = true,
    AdditionalData = Array.Empty<NameValuePair>(),
    Message = new UaLocalizedText("Motor started", "en")
};
var binary = UaMessageEncoding.EncodeExtension(log);
var verbose = UaJsonEncoding.EncodeMessage(log, options: UaJsonEncodingOptions.Verbose);
```

Binary 使用 UInt32 存在掩码；XML 输出 `EncodingMask` 并核对实际字段；JSON 按 Compact／Verbose／RawData 的制品规则处理掩码。重复控制字段、重复字段、未知掩码位、字段与控制矛盾以及截断输入明确拒绝。标准空 Union 仍编码零 UInt32 选择器，非零选择器无对应分支。

真实网络发现和读改写示例见 [StandardTypeTransportTests.cs](../tests/TGateway.OpcUa.Tests/StandardTypeTransportTests.cs)：通过 `UaComplexTypeLoader.LoadAsync` 取得 LogRecord／TrustList／配置定义，动态读改写，再由标准强类型 codec 消费。可运行的独立宿主及客户端生命周期见 [QuickStart](../samples/TGateway.OpcUa.QuickStart/README.md)。

## 直接读取已知的 Binary 扩展正文

已知扩展类型、只需要其模型结果时，可将对应的源生成读取方法传给 `UaBinaryReader.ReadExtensionObject`：

```csharp
using System;
using TGateway.OpcUa;
using TGateway.OpcUa.Protocol;

/// <summary>输入包含完整的 Binary ExtensionObject 编码，返回独立的 Argument 模型。</summary>
static Argument ReadArgument(ReadOnlySpan<byte> bytes)
{
    var reader = new UaBinaryReader(bytes);
    var argument = reader.ReadExtensionObject(
        new UaNodeId(UaBinaryEncodingIds.Argument),
        UaProtocolCodec.ReadArgument);
    reader.EnsureEnd();
    return argument;
}
```

`bytes` 必须包含扩展的编码身份、编码方式、正文长度和正文，不能仅传入 `UaExtensionObject.Body`。该入口校验指定的 Binary 编码身份，并要求生成读取器完整消费正文；嵌套结构沿用当前消息的深度和累计分配配额。返回模型中的可变数组具有独立存储，可以在输入被复用后继续使用。

需要保留未知扩展或其原始正文时，使用无参数 `ReadExtensionObject()`；已有 `UaExtensionObject` 可继续用 `UaMessageEncoding.DecodeExtension` 解码。

开发期来源检查：

```powershell
python eng/verify_protocol_data.py
```

该命令独立核对原始输入摘要、每项身份、完整范围、依赖闭包、NodeSet 父链、字段顺序／类型／数组／可选状态和枚举位索引。
