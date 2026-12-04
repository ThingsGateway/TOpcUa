# 命名空间元数据

AddressSpace 是运行时核心。命名空间既可由代码登记，也可由 NodeSet 导入；元数据目录独立于 XML，位于标准 `Server/Namespaces`。字段配置、双向投影和 `ExportNamespace` 签名由 `schema/NamespaceMetadata.xml` 源生成。独立脚本对冻结官方声明核对七个必选、五个可选属性、文件合同及43个标准身份，不复制官方实现。

服务器监听前一次事务补齐已登记 URI。应用 URI 使用 `Information.SoftwareVersion/BuildDate`；已安装 NodeSet 使用其版本及发布日期；代码 URI 未声明版本时保留空版本、UTC 最小日期。自动项公布 `IsNamespaceSubset=true`，不推断完整标准支持或静态 NodeId 范围。运行时登记或替换模型后可显式调用 `PublishRegisteredNamespaces()` 同步；值刷新保留字段实例且不推进图版本。

```csharp
var space = server.AddressSpace;
var ns = space.RegisterNamespace("urn:example:plant");
server.NamespaceMetadata.Set(new UaNamespaceMetadata {
    NamespaceUri = "urn:example:plant",
    NamespaceVersion = "设备模型一版",
    ModelVersion = "1.0.0",
    NamespacePublicationDate = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
    IsNamespaceSubset = true,
    StaticNodeIdTypes = new[] { IdType.Numeric, IdType.String },
    StaticNumericNodeIdRange = new[] { "0:4294967295" },
    DefaultRolePermissions = new[] { new RolePermissionType {
        RoleId = UaNodeIds.WellKnownRoleAnonymous,
        Permissions = PermissionType.Browse | PermissionType.Read
    } }
});
```

`Set` 后该项由宿主显式维护，后继同步不会覆盖。更新保持对象、仍存在的属性及原监控项身份；可选属性增删与授权默认值一起发布。碰撞、取消、配额或外部替代整批拒绝。移除保留业务节点和命名空间索引；namespace0 元数据不可移除。字符串、数组、角色及扩展正文均有界，公开配置和响应取得独占副本。

已有导入描述按真正的 `NamespaceUri` 属性识别，自动发布保留原值和所有权；重复 URI 或重复 URI 属性明确拒绝。`Set` 不在已有外部对象旁创建第二个描述，外部对象继续由原模型维护和卸载。`TryGet/Remove` 只管理本目录注册，不把导入对象伪装成目录拥有的注册。

授权优先级为节点显式声明、当前命名空间默认、NodeSet 模型默认、服务器默认。两层角色表按相同角色求交；显式安全零与缺省分开保存。现有会话、采样、通知队列和重传均采用当前默认值。外部元数据的属性更新也会生效，结构改变时有界重建索引，正文不变时复用已编译权限；无效正文不继续使用旧许可。改变 URI 身份需要重新同步目录，不能使旧身份继承新命名空间权限。

客户端借用现有会话，不额外建连：

```csharp
var namespaces = new UaNamespaceMetadataClient(client);
var id = await namespaces.FindAsync("urn:example:plant", token);
if (!id.IsNull) {
    var metadata = await namespaces.ReadAsync(id, token);
}
```

客户端按标准 BrowseName 和真实 URI 解析，不猜测服务端 NodeId 命名；严格校验字段类型、秩、逐项状态、数量、必选与重复，支持有界分页及取消释放续点。返回配置不共享远端值数组。

`MountNamespaceFileAsync` 挂载只读 `UaContentFileProvider`，可选回调产生该 URI 的实际交换字节。`GetNamespaceFileAsync/ExportNamespaceAsync` 配合既有 `UaFileSystemClient` 读取。文件方法需要显式 `PermissionType.Call`；仅有 Read/Browse 不授予调用。导出先产生候选字节，再复核原会话、权限、挂载和停机状态后提交；失败保持旧正文，已打开读者保留旧快照。宿主明确提供其交换格式；卸载排空导出与文件句柄，借用 provider 保留给宿主。

完整真实 TCP 例子为 [SampleNamespaceMetadata.cs](../samples/TGateway.OpcUa.QuickStart/SampleNamespaceMetadata.cs)：

```powershell
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart -c Release -f net10.0 -- namespace-metadata-roundtrip opc.tcp://127.0.0.1:48550/namespaces
```

例子验证自动/显式发现、当前会话撤权与恢复、标准文件导出、旧新快照及清理。验证范围。
