# 任意精度 Decimal

`UaDecimal` 表示标准 Decimal（`UaDataTypeIds.Decimal`）。数值为 `UnscaledValue × 10^-Scale`；整数使用 `BigInteger`，比例使用有符号 `Int16`，实例不可变。它与 `DecimalDataType` 是不同类型：Decimal 的 Binary 正文为 Scale 加有符号小端整数，整数没有内部 ByteString 长度，整个范围由外层 ExtensionObject 确定。Decimal 使用自身数据类型身份，没有虚构的独立编码节点或 StructureDefinition。

```csharp
using System.Numerics;
using TGateway.OpcUa;
using TGateway.OpcUa.Protocol;

var value = new UaDecimal((BigInteger.One << 190) + 7, scale: 12);
var binary = UaMessageEncoding.EncodeExtension(value);
var restored = (UaDecimal)UaMessageEncoding.DecodeExtension(binary)!;
var xml = UaXmlEncoding.EncodeExtension(value);
var json = UaJsonEncoding.EncodeMessage(value);

var node = new UaNode(new UaNodeId("HighPrecisionDecimal", 1),
    NodeClass.Variable, new UaQualifiedName(1, "HighPrecisionDecimal"),
    new UaLocalizedText("High precision decimal"),
    new UaNodeId(UaDataTypeIds.Decimal),
    new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, binary)), true);
server.AddressSpace.AddNode(node);
```

`server` 由独立宿主创建。线上 Variant 仍使用 ExtensionObject 标签，读写保留 Scale 与任意精度整数；不能新增非标准的 Decimal Variant 标签，也不能把数值转换成 Double。JSON 和 XML 的 `Value` 是十进制整数字符串；JSON 的 Compact／Verbose／RawData 共用这个语义，RawData 解码显式传入 Decimal 数据类型身份。字节和文本长度仍受当前编码配额限制，二进制符号八位组计入整数配额；只有比例而没有整数的 Binary 正文必须拒绝。

`Equals` 比较整数及比例的完整表示，因此 `new UaDecimal(150, 2)` 和 `new UaDecimal(15, 1)` 保持不同的声明精度。`ToString` 输出文化无关的精确科学记数表示，编码器独立输出标准字段，不使用这个展示文本代替线格式。

NodeSet2／BSD／C# 模型中的 Decimal 字段使用 `UaExtensionObject` CLR 存储；专用数值通过上面的静态 codec 生成正文。NodeSet 源生成模型还校验 Decimal 字段及其标量别名的具体身份，数组和矩阵逐元素检查。动态发现器可装载 Decimal 本身及其别名，注册表保留字段身份并拒绝把普通结构写入 Decimal 字段。未知厂商类型仍按原合同保留，不能冒充已知 Decimal。

可运行的完整例子见 [SampleDecimal.cs](../samples/TGateway.OpcUa.Validation/SampleDecimal.cs)，在项目目录执行：

```powershell
python eng/verify.py samples --sample Validation
```

例子实际执行 Decimal 类型发现、XML 网络读取、整数修改、Binary 写入和再次读取，整数超过 UInt64／CLR decimal。静态模型、动态描述器和运行时 NodeSet 测试见 [DecimalTests](../tests/TGateway.OpcUa.Tests/DecimalTests.cs)、[DecimalModelTests](../tests/TGateway.OpcUa.Tests/DecimalModelTests.cs) 和 [DecimalTransportTests](../tests/TGateway.OpcUa.Tests/DecimalTransportTests.cs)。
