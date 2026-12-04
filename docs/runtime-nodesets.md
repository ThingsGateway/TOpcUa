# 运行时 NodeSet 模型

`UaNodeSet.Parse` 读取标准 NodeSet2 XML 的独占快照，`UaAddressSpace.InstallNodeSets` 将同批模型、版本、节点和引用原子安装或替换。运行时绑定使用生成的标准名称分派、XML/Binary codec 和标准结构身份遍历，不使用反射或动态 CLR 类型。文件可以重复安装到不同命名空间顺序的独立服务器。

```csharp
var document = UaNodeSet.Parse(await File.ReadAllBytesAsync("Machine.NodeSet2.xml", token));
var changes = server.AddressSpace.InstallNodeSets(new[] { document }, token);
var models = server.AddressSpace.GetNodeSetModels();
server.AddressSpace.RemoveNodeSets(new[] { "urn:example:machine" }, token);
```

多个文档应一次提交。源索引按 URI 映射，八种 NodeClass、正反重复引用、声明类型、属性、值与结构/枚举/Union 定义先绑定到暂存图。跨文件继承不要求文件顺序；Definition 只列新增字段，发布的 DataTypeDefinition 包含继承字段。AllowSubTypes 与可选存在位分别解释。RequiredModel 必须存在；有发布日期时检查最低日期，没有日期时检查显式版本文本，不按字符串大小比较版本。

替换以 ModelUri 为键。被替换类型的命名依赖者和实际声明消费者需要同批重建；失败保留原图、版本、NamespaceArray 和 ServerArray。卸载也检查结构字段、父类型、类型定义和编码依赖。模型所有权固定实际节点实例，宿主删除后用同 NodeId 创建的新实例不属于旧模型，卸载不会误删它，重新导入也不能抢占其身份。成功替换退役旧实例，旧监控项不会自动绑定同标识的新实例；应用按模型通知重建相关监控项。

成功装卸发出与地址空间事务相同的 ModelChange 通知。命名空间和服务器目录位置不回收，防止旧身份变成另一个模型。普通数据读取不查询模型目录。`GetNodeSetModels` 返回独占只读清单，旧快照不随未来替换改变。

值先按源目录解码，再按实际协议类型绑定。标准 Binary ExtensionObject 内的继承字段、数组、内联结构、Variant、DataValue 和嵌套扩展对象通过生成字段遍历重绑定；未知 XML 正文和 XmlElement 保持不透明，不因包含 `Identifier` 或 `NamespaceIndex` 名称被改写。远程引用保留方向、绝对命名空间和按 URI 重排的服务器索引，服务器表只在事务成功时发布。

当前运行时导入面向自定义模型，不允许覆盖标准 namespace0。完整标准模型安装另属后续工作；权限声明需后续权限模块承接。未知 Binary 正文在目录索引变化时明确返回 BadNotSupported，避免内部 NodeId 被静默损坏；自定义结构正文的完整注册和重绑定仍需补齐。以上边界保持在能力清单中，不将它们算作已完成。

可运行的 TCP 生命周期例子：

```powershell
python eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart -c Release -f net10.0 -- nodeset-roundtrip
```

[SampleNodeSets.cs](../samples/TGateway.OpcUa.QuickStart/SampleNodeSets.cs) 在同一客户端会话中读取安装值、替换值、卸载错误及重新安装值，同时验证 URI 索引和旧实例退役。输出包含 `PASS: NodeSet installed, replaced, removed and reinstalled over TCP; URI identity stayed stable.`。

验证来源。性能覆盖解析、别名链、目录绑定、跨文档定义、事务副本、远程边、值转换、模型目录和旧实例同时存活的成本，归入 S04/X09/B05/B06/B09。
