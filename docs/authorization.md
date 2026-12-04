# 会话角色与节点权限

独立服务器通过 `UaServer.Authorization` 配置授权。用户名、用户证书或匿名身份先完成真实认证；`ResolveRoles` 收到不可变的 `UaAuthenticatedUser`，包含令牌类别、主体、应用 URI 和会话令牌。用户名主体为实际账户名，证书主体为用户证书 SHA256，匿名主体为客户端应用 URI。密码及用户签名不进入授权对象。

可运行示例在 [SampleAuthorization.cs](../samples/TGateway.OpcUa.QuickStart/SampleAuthorization.cs)，展示加密用户名会话、动态撤权、拒绝写入后的原值、权限分离和恢复。它只使用公开 API，不启动 TGateway。

在项目根目录运行，身份目录必须为本次新目录：

```powershell
$authorizationStamp = Get-Date -Format yyyyMMdd-HHmmss
$authorizationPki = Join-Path (Resolve-Path ..).Path ".codex-temp\opcua\examples\authorization\$authorizationStamp"
python eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart -c Release -f net10.0 -- security-pki $authorizationPki
python eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart -c Release -f net10.0 -- authorization-roundtrip opc.tcp://127.0.0.1:48491/authorization SignAndEncrypt $authorizationPki
```

预期输出：

```text
PASS: authenticated roles, distinct attribute permissions, denied write without side effects, revocation and recovery.
```

目标框架为 `net10.0`。所选策略必须与生成身份匹配，默认 `Basic256Sha256`；本示例明确要求 `SignAndEncrypt`。

## 配置规则

| 入口 | 合同 |
| --- | --- |
| `UaAuthorizationOptions.ResolveRoles` | 每次访问同步解析附加角色；返回内存在本次同步调用期间保持稳定。最多1024项，空 NodeId、超量或回调异常拒绝本次访问，不缓存错误。稳定角色数组可以复用，避免每次读取重新分配 |
| `UaNodeOptions.RolePermissions` | 节点第一层权限，安装或协议写入时编译为独占表；同一角色重复声明先求并集 |
| `UaNodeOptions.UserRolePermissions` | 第二层限制，与第一层按同一 RoleId 求交，再合并当前主体持有的角色。不能用另一个角色补齐被拒绝的交集 |
| `DefaultRolePermissions`、`DefaultUserRolePermissions` | 自定义命名空间的节点没有非空声明时采用。显式空表同样回退；namespace0不继承这些应用默认值 |
| `AccessRestrictions` | `SigningRequired`、`EncryptionRequired`、`SessionRequired` 独立生效。Browse仅在 `ApplyRestrictionsToBrowse` 时应用这些限制。显式零与缺失声明不同 |
| `DefaultAccessRestrictions` | 自定义命名空间未显式声明时采用。写入标准 Null 可清除节点的可选声明，重新采用默认值 |

匿名主体自动具有 `UaNodeIds.WellKnownRoleAnonymous`，用户名和用户证书主体自动具有 `WellKnownRoleAuthenticatedUser`。其它标准或业务角色由宿主明确授予。未配置节点声明和默认表时保持原有访问合同。

类型节点及其声明子节点的 Browse、Read、ReadRolePermissions 保持标准类型系统可见性，忽略节点角色及 AccessRestrictions；Call、ReceiveEvents、Write 和历史读取等其它操作继续完整授权。会话退休、节点删除和凭据到期不被此规则豁免。

NodeSet 的模型默认、节点覆盖、RoleId 别名和命名空间 URI 均在发布前绑定和校验。非法声明不能部分替换已经可用的模型。

## 服务与属性

线上 Read/Write/Call、节点及引用管理、Browse/BrowseNext、Translate、历史和订阅在实际数据访问或副作用前校验。`UserAccessLevel`、`UserExecutable` 和 `UserWriteMask` 反映当前角色能够使用的能力。宿主本地 `UaNode.Read`、`UpdateValue` 等可信 API 不附带客户端会话；宿主负责决定是否允许外部代码调用它们。

| 可写属性 | 所需动态权限 | 额外条件 |
| --- | --- | --- |
| `Value` | `PermissionType.Write` | 变量本身及静态用户访问位、类型、秩、范围、品质和时标检查 |
| `RolePermissions` | `WriteRolePermissions` | `AttributeWriteMask.RolePermissions`，完整标准 `RolePermissionType[]` ExtensionObject 数组；整表校验后发布 |
| `Historizing` | `WriteHistorizing` | `AttributeWriteMask.Historizing`，变量 Boolean 标量；归档开关属性不自动替宿主采集和存储数据 |
| `AccessRestrictions` | `WriteAttribute` | 对应可写位及 UInt16 标量，或清除声明的标准 Null |
| `Description` | `WriteAttribute` | 对应可写位及 LocalizedText 标量 |
| `WriteMask`、`UserWriteMask` | `WriteAttribute` | 各自可写位及 UInt32 标量 |
| `AccessLevel`、`UserAccessLevel`、`MinimumSamplingInterval` | `WriteAttribute` | 变量的各自可写位及Byte、Double标量，实际影响读写和采样 |
| `IsAbstract`、`Symmetric`、`InverseName`、`Executable`、`UserExecutable` | `WriteAttribute` | 适用类别和各自标准类型，实际影响类型准入或方法执行 |

元数据写入同时要求服务器 `WriteMask` 与静态 `UserWriteMask`，不接受 IndexRange、附带坏品质或时间戳。通用属性写权限不能替代角色表或归档开关的专属权限。`UserRolePermissions` 为按当前主体计算的只读属性。[节点标量属性](node-attributes.md)列出最新合同、用法和剩余模型属性。

按类型声明调用对象方法时，实际实例的同限定名称方法决定执行目标和权限；异步结果也复查该实际节点。声明上的较宽权限不能授权被限制的实例方法。

## 生命周期

成功重新激活固定新的已认证上下文，退休旧请求及浏览/历史续点；失败认证保留原身份、续点和队列。订阅上下文具有独立寿命，关闭但保留订阅后仍按原主体动态授权，后续转移必须通过目标身份的当前权限。

采样、工程量范围、事件实际来源/类型、历史初值聚合、Publish、Republish和Transfer均保存或复查实际依赖。撤权清除已排队正文，重传拒绝后该缓存不会因重新授予而复活。重新授予后恢复当前采样，不重放已拒绝的旧秘密。类型声明读取不赋予实例事件接收或历史读取权限。

授权在各实际访问和结果交付边界检查；宿主角色来源在任意最后检查之后变化，不构成跨所有线程的全局原子撤权事务。
