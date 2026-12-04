# 标准历史能力发现

独立 AddressSpace 可以安装历史能力图，无需先安装角色管理。只有已存在标准 RoleSetType 时才追加能力类型上的可选 RoleSet 声明；完整 UaServer 在构造阶段安装角色类型，仍发布原有两组角色声明及真实角色实例。provider 校验失败和标准身份冲突仍拒绝整批模型，修正后可在原空间重试。

服务器首次启动时在 `Server → ServerCapabilities → HistoryServerCapabilities` 安装标准能力对象及其类型声明。所有身份来自 `StandardIdentifiers.xml` 源生成常量。实际函数对象和两个 `AggregateFunctions` 目录使用同一份源生成聚合目录；历史目录按provider声明安装，实时目录当前包含36个数据函数。

内置 `UaMemoryHistoryStore` 和 `UaFileHistoryStore` 显式实现 `IUaHistoryCapabilitiesProvider`，公布数据／事件读取、数据及事件增改删、注释插入、服务器时标和37种处理历史函数。能力不代替逐节点 AccessLevel、UserAccessLevel 或 EventNotifier 权限。实时聚合无需配置历史provider。

自定义provider可以声明较小范围：

```csharp
public UaHistoryCapabilities Capabilities { get; } = new()
{
    AccessHistoryData = true,
    MaxReturnDataValues = 128,
    AggregateFunctions = Array.AsReadOnly(new[] { UaNodeIds.AggregateFunctionAverage })
};
```

该属性属于同时实现 `IUaHistoryStore` 和 `IUaHistoryCapabilitiesProvider` 的宿主provider；其业务方法必须真实实现所声明操作。未实现可选声明合同的provider仍可接收历史请求，但标准对象保守公布关闭状态与空函数目录，不据 `UpdateAsync` 方法存在推断写能力。声明事件或注释能力必须同时提供对应可选provider合同；AnnotationCount要求独立注释合同。

服务器在启动时复制函数清单；调用方后续修改列表或替换声明不能改变已安装目录及会话页上限。清单限制1024项，空身份、重复身份、缺少合同和不存在的函数对象在安装前拒绝。模型通过单次地址空间事务安装，身份冲突不会覆盖宿主节点，也不会发布部分图。监听失败重试复用已经成功安装的快照；声明错误则可修正后重试。

MaxReturnDataValues与MaxReturnEventValues分别取服务器PageSize和provider对应上限的较小值；provider的零表示没有额外限制。真实HistoryRead使用相同上限，客户端较小的NumValuesPerNode进一步收紧。新鲜查询及其全部续点保持固定页大小，数据上限不影响事件页。未声明读取能力时相应标准属性公布零。

所有能力属性为只读标量，类型和实例使用不同标准NodeId；函数目录成员通过Organizes引用指向AggregateFunctionType对象。实际网络用法见[SampleHistoryCapabilities](../samples/TGateway.OpcUa.Validation/SampleHistoryCapabilities.cs)。

内置provider通过`IUaHistoryDataConfigurationProvider`公布实际计算合同。`UaHistoryOptions.DataConfigurations`按变量身份指定不可变`UaHistoricalDataConfiguration`；未覆盖的变量使用`Stepped`和`AggregateConfiguration`默认值。构造时复制配置字典，后续清空原字典不会改变计算。不同配置使用非零命名空间的`ConfigurationId`，多个变量可以共享具有完全相同值的配置身份：

```csharp
var options = new UaHistoryOptions
{
    DataConfigurations = new Dictionary<UaNodeId, UaHistoricalDataConfiguration>
    {
        [signalId] = new()
        {
            ConfigurationId = new UaNodeId("History.Stepped.Configuration", 1),
            Stepped = true,
            AggregateConfiguration = new UaAggregateOptions { PercentDataGood = 50 }
        }
    }
};
using var history = new UaMemoryHistoryStore(options);
```

首次启动时，已有历史变量通过`HasHistoricalConfiguration`引用真实`HistoricalDataConfigurationType`对象，包含Stepped、四个品质属性、ServerTimestampSupported和函数目录。默认对象使用源生成`UaNodeIds.HAConfiguration`及标准子节点；业务配置的子身份由完整根身份无歧义派生。配置身份冲突、非法品质或与宿主已有节点冲突会拒绝整个启动模型，不发布部分图。

逐变量Stepped同时作用于指定时刻和时间加权历史聚合；`UseServerCapabilitiesDefaults`使用该变量品质，显式请求配置仍可覆盖。完整TCP例子见[SampleHistoricalConfiguration](../samples/TGateway.OpcUa.Validation/SampleHistoricalConfiguration.cs)。配置由宿主提供，不写入文件归档；重开时须重新提供，省略时采用本次默认值。实时[历史初值](aggregate-initial-history.md)和独立[注释输入](aggregate-annotations.md)已接入；运行时新增历史变量的自动配置绑定与完整namespace0仍继续实施。
