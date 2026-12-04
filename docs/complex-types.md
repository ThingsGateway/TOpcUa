# 复杂类型用法

未知模型通过当前客户端的服务通道发现，不创建额外连接。绑定 `UaClient` 时，实际会话创建、关闭、到期和断线自动失效模型；应用负责连接、创建会话及ModelChange通知：

```csharp
using var loader = new UaComplexTypeLoader(client);
var descriptor = await loader.LoadAsync(dataTypeId, cancellationToken);
var value = loader.Registry.Decode(extensionObject)
    ?? throw new InvalidOperationException("Unknown encoding identity.");
value["Label"] = "updated";
var writtenValue = loader.Registry.Encode(value);
```

`dataTypeId` 是变量声明的数据类型节点；`extensionObject` 来自该变量的真实 Read 结果。写回使用 `writtenValue` 构造 ExtensionObject Variant，再调用客户端 Write。完整的现代可选结构/Union 示例在 [QuickStart](../samples/TGateway.OpcUa.QuickStart/README.md)；旧版字典的真实读改写、分页与导入流程对应测试。

需要独立修改模型值时可直接复制，不必先编码再解码：

```csharp
var copy = loader.Registry.DeepClone(value);
bool sameContent = loader.Registry.ContentEquals(value, copy);
```

这两个入口固定同一目录代次，复制全部有效字段和可变正文，比较存在位、Union 选择器、矩阵形状与实际内容；旧代描述器和错误嵌套布局明确拒绝。可传 `UaEncodingLimits` 限制共享递归及累计操作成本。编译期模型的 `DeepClone/ContentEquals` 用法见[业务源生成](source-generation.md)。

发现器优先使用 DataTypeDefinition；旧版结构沿编码、描述和字典引用读取 Binary 定义，支持同一依赖图混用新旧定义。直接装载旧版枚举可读取 EnumValues、EnumStrings 或服务器公布的 Binary 字典。字段名区分大小写，可选字段的缺失与显式 null 分开保存。

OptionSet 由父类型区分整数型和结构型。EnumDefinition 的成员保存位索引；旧版 unsigned 派生类型有 OptionSetValues 属性时按整数位集合发现，没有属性时仍是普通标量别名。结构型保存独立的 Value/ValidBits 字节串，通过 HasEncoding 完整分页选择 Default Binary。具名动态位访问使用 `UaOptionSetBits`。

离线 Binary 字典可以显式绑定到本次会话的节点身份，不依赖动态 CLR 类型：

```csharp
var sampleType = new UaNodeId("SampleType", modelNamespaceIndex);
var sampleBinary = new UaNodeId("SampleType.Binary", modelNamespaceIndex);
var bindings = new[]
{
    new UaBinaryTypeBinding(modelNamespaceUri, "SampleType", sampleType, sampleBinary)
};
var descriptors = UaBinarySchema.Parse(new[] { dictionaryBytes }, bindings);
var registry = new UaComplexTypeRegistry();
registry.Register(descriptors);
var sample = new UaStructureValue(descriptors.Single(item => item.DataTypeId == sampleType));
sample["Reading"] = 42.5;
var encoded = registry.Encode(sample);
```

上述字典需要声明 `SampleType` 的 `Reading` 字段为 BinarySchema `Double`。`dictionaryBytes`、URI 与 namespace 索引由应用提供；导入字典一并传给 Parse。解析器不访问 Import 的 Location 地址，任何字段布局、身份歧义或配额错误都在注册前失败。

会话变化后必须重新发现并重新读取值，注册表会拒绝旧代次值的编码。`loader.Dispose()` 解除客户端通知，清空其注册表并取消共享发现，不关闭调用方的客户端。传入共享注册表时同样遵守清空合同；自定义 `IUaServiceTransport` 没有会话通知，仍须显式调用 `loader.Invalidate()`。模型本身变化但会话不变时也需显式失效，准确边界。

跨会话保存类型身份时使用 URI 文本，再按新会话的真实 NamespaceArray 解析：

```csharp
var oldContext = new UaTextEncodingContext(oldNamespaceUris);
var stableTypeId = oldContext.FormatNodeId(descriptor.DataTypeId);
var newContext = new UaTextEncodingContext(newNamespaceUris);
var currentTypeId = newContext.ParseNodeId(stableTypeId);
```

两个 URI 表均由应用读取并持有，未知本地URI不会自动追加；旧值仍须重读，不能只修改其索引。已知 NodeSet2/BSD/C# 模型可通过[业务源生成](source-generation.md)生成强类型字段和直接 Binary、JSON、XML codec，并按当前URI表重新绑定。XML 编码节点、继承字段 schema URI、字典目录与描述查询见[XML 用法](xml-encoding.md)。
