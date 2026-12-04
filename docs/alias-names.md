# AliasNames

独立实现 Part17 的 `AliasNameType`、`AliasNameCategoryType`、`AliasFor`、`Aliases`、`TagVariables`、`Topics`、类型占位、四个标准方法与 `LastChange`。声明在 `schema/AliasNames.xml`，增量源生成方法参数、标准分类绑定和强类型客户端；标准编号使用 `UaNodeIds` / `UaStatusCodes`。`eng/verify_alias_names.py` 从已冻结的官方标准声明独立核对四种签名、三种分类、两种正文和73个节点身份，没有复制官方实现。

## 内存目录

```csharp
/// <summary>独立宿主拥有业务目标与分类，分类删除不会删除业务变量。</summary>
static void InstallAliases(UaServer server)
{
    var category = new UaNodeId("Aliases/Plant", 1);
    var target = new UaNodeId("Plant/Temperature", 1);
    server.AddressSpace.AddNode(new UaNode(target, NodeClass.Variable, new(1, "Temperature"),
        new("温度"), UaNodeIds.Double, new(UaVariant.FromDouble(23.5))));
    server.Aliases.AddCategory(new() { Id = category, BrowseName = new(1, "Plant") });
    var statuses = server.Aliases.AddAliases(category, new[] { "温度😀" },
        new[] { new UaExpandedNodeId(target) }, null, UaNodeIds.AliasFor);
    if (statuses[0] != UaStatusCodes.Good) throw new UaException(statuses[0], "Alias installation failed.");
}
```

命名空间须先登记。查询递归包含后代分类，名称使用标准 LIKE 的 Unicode 字符语义，可按引用类型及子类型筛选。详细结果保留实际分类、目标和逐目标服务器 URI。数字与 URI 表达的等价目标用于去重，返回仍保留原始身份。返回数组与目录互不共享，离线和远程目标可作为前向引用保存；本地目标后来安装后，显式刷新可以补上逆引用。

增删只作用于命名分类，状态与输入逐项对应。重复目标、坏名称、非法命名空间和容量不足不会阻止同批其他合法映射；成功的非空批次只推进一次 `VersionTime`，全失败及空批不推进。版本基于2000年UTC纪元，重复秒、回拨及回卷有明确处理。分类及其后代的移除、引用更新和目录发布使用同一模型事务，提交后的通知异常不会回滚已经发布的数据。外部同编号替代对象不会被旧目录覆盖或清理。

`UaAliasCategoryOptions` 控制详细查询、增删方法、LastChange、物化和自动刷新。关闭 `RefreshNodesOnChange` 保留首次物化快照，查询继续读取当前数据；`RefreshNodes` 显式更新。三个标准分类默认提供查询和变更方法，但不物化别名节点。自定义分类默认物化。线上增删默认要求加密通道和当前 `SecurityAdmin`，查询继续遵循节点权限；同步宿主 API 是可信本地装配入口。

## 客户端

`UaAliasNamesClient` 借用已有 `IUaServiceTransport`，不拥有 Session，也不重放未知结果的变更。四个入口由声明生成：`FindAliasAsync`、`FindAliasVerboseAsync`、`AddAliasesToCategoryAsync`、`DeleteAliasesFromCategoryAsync`。请求及响应遵循实际方法的参数顺序、秩和编码身份，服务状态、方法状态、逐参数状态、单输出和逐项状态数量均严格检查。损坏结构、错误状态宽度及取消后的迟到结果明确拒绝。

完整可运行入口为 [SampleAliasNames.cs](../samples/TGateway.OpcUa.QuickStart/SampleAliasNames.cs)：

```powershell
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart -c Release -f net10.0 -- alias-names-roundtrip opc.tcp://127.0.0.1:48548/aliases
```

例子在明确的环回 None 端点上，仅为自定义演示分类关闭线上变更的加密管理员要求。它真实调用四个方法、递归查找 Unicode 名称、核对精确逐项错误、浏览实际目标，删除别名后继续读回23.5。

## 外部后端

`server.Aliases.Stores.Register(store, ownerId)` 注册借用的 `IUaAliasStore`。宿主先安装分类，后端的 `Categories` 在注册时复制；后端负责直接成员的快照、事务、持久化和变更版本。前端负责递归、LIKE、引用过滤、独占副本、输出及工作预算。同步 `server.Aliases` 入口只操作内存目录，异步 `Stores` 和线上方法根据当前注册选择后端。

同一分类只有一个后端所有者；多个宿主可共享同一后端并各自拥有租约。相同 `ownerId` 替代旧代，旧租约释放不撤销新代。`contributor: true` 动态提供只读贡献，永远不接收变更、不能拥有分类版本。移除、替代或分类换代期间的在途查询不发布旧结果，已可能提交的变更不自动重放。后端调用不持有地址模型锁。

物化分类注册后开始首次刷新。后端 `Changed` 更新版本并合并自动刷新资格；增删返回后也安排刷新，允许没有同步事件的后端完成模型更新。单实例只使用一个非重入 `TimerX`，每个注册分类最多一个待处理资格。读取期间发生新事件时拒绝旧正文和旧版本，再处理合并的后继读取。`registration.RefreshCompletion` 可等待当前资格并观察错误；后继成功清除该分类最近失败。自动刷新关闭时保留首次快照，`Stores.RefreshNodesAsync` 仍可显式更新。

注册、查询和物化共享分类、映射、名称、结果及搜索工作预算；浏览模型另在相同映射上限内检查全部本地/冻结/外部快照。关闭服务器先停止准入和后继调度，再取消并排空全部外部调用，最后逐个解绑事件。后端和宿主分类始终由宿主拥有。解绑失败不隐藏已经发布的新租约，旧租约的 `ReleaseError` 可观察失败；停止会重试失败资源，其他后端仍会清理，最终聚合收尾异常。
