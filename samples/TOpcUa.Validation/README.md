# 独立功能验证示例

[SampleAnnotationMonitoring](SampleAnnotationMonitoring.cs) 安装标准Annotations属性，经真实TCP核对独立注释初值3／1、实时插入两条再删除一条的准确计数1、原始重传正文和父变量Value不变。组合身份、初值与提交顺序及预算见[注释聚合](https://common.thingsgateway.cn/docs/opcua/aggregates/)。

[SampleAggregateInitialHistory](SampleAggregateInitialHistory.cs) 先经TCP归档五个原始值，再从过去起点创建Average监控，核对首批两个历史区间的5／25、完整品质和双时标。完整分页、异步交接、配额和失败合同见[聚合历史初值](https://common.thingsgateway.cn/docs/opcua/aggregates/)。

[SampleHistoricalConfiguration](SampleHistoricalConfiguration.cs) 为相同0／100原始值配置线性和阶梯变量，经TCP核对5秒的指定时刻结果50／0、TimeAverage2结果50／0，以及各变量的标准历史配置引用。文件重开须由宿主重新提供配置；完整合同见[历史配置](https://common.thingsgateway.cn/docs/opcua/history/)。

[SampleAggregateMonitoring](SampleAggregateMonitoring.cs) 使用系统时钟和真实TCP创建一秒Average监控，读取实际AggregateFilterResult，核对常量25的精确均值、完整品质和区间双时标，最后删除自有订阅。原始样本、队列、修改及当前边界见[实时聚合](https://common.thingsgateway.cn/docs/opcua/aggregates/)。

[SampleHistoryCapabilities](SampleHistoryCapabilities.cs) 经TCP读取HistoryServerCapabilities及页上限，浏览37个历史函数和具备注释provider时的37个实时函数，核对实际AggregateFunctionType、Average身份及AnnotationCount所在目录。自定义provider声明能力的用法见[历史存储](https://common.thingsgateway.cn/docs/opcua/history/)。

[SampleHistory](SampleHistory.cs) 通过真实TCP执行历史插入／替换、错误类型拒绝、两页原始值、准确旧版本、指定时刻插值、TimeAverage2 和独立注释流的读写与 AnnotationCount。内存归档由宿主显式安装；跨进程持久恢复见[History示例](../TOpcUa.History/README.md)，详细合同见[历史存储](https://common.thingsgateway.cn/docs/opcua/history/)。

[SampleDecimal](SampleDecimal.cs) 使用超过 UInt64／CLR decimal 的整数安装标准 Decimal 变量，通过真实 TCP 发现特殊内置存储、读取 XML、修改后写入 Binary 并再次读取。Scale 与整数分别核对，专用源生成 codec 不使用 DecimalDataType DTO 的 ByteString 长度或 Base64 文本；详细用法见[任意精度 Decimal](https://common.thingsgateway.cn/docs/opcua/data-types/#decimal)。

在项目根目录运行：

```powershell
python eng/verify.py samples --sample Validation
```

运行器在 net10.0 启动真实 TCP 闭环，异常返回非零。默认不发布 AOT 或执行性能基准。

[Generated.NodeSet2.xml](Generated.NodeSet2.xml) 是编译期业务输入，生成类在 csproj 中显式配置为 `ValidationModel`。其中包含 UInt64 整数 OptionSet、超过八字节的结构 OptionSet，以及带可选字段和数组的 Measurement。

[SampleGeneratedModel](SampleGeneratedModel.cs) 展示服务端按当前 URI 表安装描述器和变量，客户端重新读取 URI 表后进行强类型读改写。示例核对 UInt64 最高位、两个 ByteString 的独立性、具名位访问、直接深复制和内容比较；动态发现器还读取同一模型并独立复制，写入后再通过网络读回。

业务 API 可以直接使用生成类型：

```csharp
var copy = reading.DeepClone();
copy.Features!.SetBit(ValidationModel.FeaturesBit.Extended, false);
bool unchanged = reading.ContentEquals(copy);
var extension = model.EncodeMeasurement(copy);
```

`reading` 来自 `model.DecodeMeasurement`，`model` 绑定当前连接的 NamespaceArray。`SetBit` 的 null 表示清除有效位，读取无效位返回 null。`DeepClone` 复制参与协议的字段和所有可变正文，原始值继续保留原状态。

[Legacy.NodeSet2.xml](Legacy.NodeSet2.xml) 与 [Legacy.bsd](Legacy.bsd) 共同生成 `LegacyModel`：前者声明身份，后者声明可选字段及数组的线布局。[SampleBinaryModel](SampleBinaryModel.cs) 使用该模型安装变量，检查 UInt64.MaxValue、Int32 极值数组、独占复制、显式 null、TCP 写回与在线发现互读。随后通过 `ExportBinaryModel` 导出同代 NodeSet/BSD 包，独立解析导出字典并检查相同数值和存在位。源生成配置和保存模型包的用法见[业务模型文档](https://common.thingsgateway.cn/docs/opcua/source-generation/)。

[CSharpMeasurement](CSharpMeasurement.cs) 使用 UaDataType/UaField 特性声明模型，直接生成 `CSharpBindings`，无需 AdditionalFiles。[SampleCSharpModel](SampleCSharpModel.cs) 安装独立 URI 及变量，客户端读取真实 NamespaceArray 后重新绑定；检查 UInt64 极值、空数组、独占克隆、存在的 null Label、网络写回和独立类型发现器的逐字段结果。声明类负责描述合同，实际编码和业务操作使用 `CSharpBindings.CSharpMeasurementValue`。

[SampleModelLifecycle](SampleModelLifecycle.cs) 使用同一源生成模型演示注册表的 `InstallModels` / `RemoveModels`：显式版本从1.0切换到2.0，旧目录快照保持原版本，旧值描述器被拒绝，新值仍保持极值和存在位。随后用 `UaTextEncodingContext` 保存稳定URI，重排namespace表并重新绑定3.0模型，检查新索引、UInt64极值及旧编码退场，最后移除模型。它展示类型注册表事务和URI重绑，地址空间节点事务和自动模型变更集成仍需独立完成。

示例的本库闭环不替代官方双向协议验证。

[SampleJsonCodec](SampleJsonCodec.cs) 演示 `UaJsonEncoding.EncodeVariant/DecodeVariant` 和标准 `ReadRequest/ReadResponse` 消息：UInt64矩阵保持极值及维度，NodeId保存业务URI，未知内联JSON在来源缓冲被修改后仍可独立重写。业务部分分别用生成模型和动态目录读取独立黄金JSON，核对UInt64最高位、NaN、结构位集合、可选null和数组独占性。

上述 NodeSet2/BSD/C# 三个网络示例把实际读回值交给 `EncodeXJson`、`UaComplexTypeRegistry.DecodeJson/EncodeJson` 和 `DecodeXJson` 互读，文本上下文绑定真实 NamespaceArray。静态字段路径直接访问业务属性，动态字段路径固定同代目录，均不以Binary往返实现JSON。示例另外显式注册 `IUaJsonModelCodec`，通过通用Variant入口在生成模型和线上发现目录之间逐一运行Compact/Verbose/RawData，检查抽象类型身份。

[SampleXmlCodec](SampleXmlCodec.cs) 在业务 namespace 安装后注册三份 `IUaXmlModelCodec`。NodeSet2、BSD 和 C# 示例分别运行 `EncodeXXml/DecodeXXml`，在线发现准确 XML 编码 ID，并通过真实 TCP 请求 `Default XML` 与 `Default Binary`。静态绑定和动态目录分别将 XML 转回准确 Binary 正文，同时检查存储不变和独占输出。标准服务、UInt64 矩阵、逐项错误以及 XML 字典声明提取也由示例运行；完整用法和字典读取边界见 [XML 编码](https://common.thingsgateway.cn/docs/opcua/encoding/)。
