# 标准角色管理

独立 Server 内置 `UaRoleManager`，不需要网关账号库或 NodeSet/XML。构造时安装 RoleSetType、RoleType、占位及九个标准角色，监听前补齐实际 ServerCapabilities 和两组类型中的 RoleSet。身份、六属性及八方法签名从 `RoleModel.xml` 源生成，不反射或运行时解析声明。

## 初始化

```csharp
await using var server = new UaServer
{
    UserNameValidator = ValidateUser,
    Security = serverSecurity
};
server.Roles.AddIdentity(UaRoleIds.SecurityAdmin, new IdentityMappingRuleType
{
    CriteriaType = IdentityCriteriaType.UserName,
    Criteria = "administrator"
});
var reader = server.Roles.AddRole("ProductionReader");
server.Roles.AddIdentity(reader, new IdentityMappingRuleType
{
    CriteriaType = IdentityCriteriaType.UserName,
    Criteria = "operator"
});
var variable = new UaNode(new UaNodeId("Temperature", 1), NodeClass.Variable,
    new UaQualifiedName(1, "Temperature"), new UaLocalizedText("温度"),
    UaNodeIds.Double, new UaDataValue(UaVariant.FromDouble(23.5)),
    options: new UaNodeOptions
    {
        RolePermissions = new[]
        {
            new RolePermissionType
            {
                RoleId = reader,
                Permissions = PermissionType.Browse | PermissionType.Read
            }
        }
    });
server.AddressSpace.AddNode(variable);
server.AddressSpace.AddReference(UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, variable.NodeId);
```

`ValidateUser`、`serverSecurity` 由宿主提供，完整证书与密码所有权见例子。`Configure` 整份替换，逐项 Add/Remove 走同一验证和事务。输入、返回结构及属性正文独占；失败、取消、容量耗尽或原节点替换保持原配置。角色名全目录唯一，NamespaceUri 只限定已注册 BrowseName 命名空间，NodeId由服务器在应用命名空间分配。

Anonymous、AuthenticatedUser、TrustedApplication三保留映射不可改，返回 `BadRequestNotAllowed`；九个标准根不可删，返回 `BadNoDeleteRights`，其余标准角色映射可配。新角色两个Exclude初值true，空身份列表不授予角色。

## 远端客户端

```csharp
var roles = new UaRoleClient(connectedClient);
var role = await roles.AddRoleAsync("ProductionReader", modelUri, token);
await roles.AddIdentityAsync(role, new IdentityMappingRuleType
{
    CriteriaType = IdentityCriteriaType.UserName,
    Criteria = "operator"
}, token);
var configuration = await roles.ReadAsync(role, token);
await roles.SetApplicationsExcludeAsync(role, false, token);
await roles.AddApplicationAsync(role, "urn:my:client", token);
await roles.RemoveApplicationAsync(role, "urn:my:client", token);
await roles.RemoveIdentityAsync(role, configuration.Identities[0], token);
await roles.RemoveRoleAsync(role, token);
```

另有 `AddEndpointAsync`、`RemoveEndpointAsync` 和 `SetEndpointsExcludeAsync`。六属性一次路径转换再批读，结构保持ExtensionObject[]；可选缺失用标准默认，必选缺失、远程/歧义/未完成路径及错误数量/类型/秩/正文拒绝。每个变更只发一次，保留远端服务、方法、参数状态。取消拒绝迟到成功响应，不能保证远端已提交的变更回滚。

实际SecurityAdmin才可管理。AddRole/RemoveRole要求签名，六属性及映射六方法要求加密；RoleType方法声明解析到实例再按实例授权。原会话在提交时失效不能发布副作用；重入目录换代返回 `BadInvalidState`，不能覆盖赢家配置。

## 规则合同

| CriteriaType | 匹配来源 |
| --- | --- |
| UserName | 已验证UserName令牌的准确用户名，区分大小写 |
| Thumbprint | 真正验证用户证书链的叶、issuer或root的标准Thumbprint大写十六进制；与用户Subject的SHA256分开 |
| X509Subject | 同一验证链，DER解析规范顺序的 `CN="..."/O="..."` 等文本，不按逗号切分或截断匹配 |
| Role / GroupId | ResolveClaims为当前认证主体提供可信claims；Role可用 `iss/role` 限定签发者 |
| Anonymous / AuthenticatedUser | 实际Anonymous / 非Anonymous用户令牌 |
| Application | 已验证签名应用与准确ApplicationUri，同时必须使用Anonymous用户令牌 |
| TrustedApplication | 已验证可信应用证书和签名的安全通道 |

None会话自报URI不能用于应用规则，CA资料只取完成信任、用途及撤销校验后的选定链。非空Applications先要求签名应用证明再依Exclude筛选，空列表不追加筛选。Endpoints默认字段在匹配时通配；重复和删除使用完整存储等价。CustomConfiguration只有ResolveCustomRole显式true才额外授予。

当前会话与订阅随目录代次撤权，不需重连；稳定目录缓存绑定模型代次，有动态claims/自定义回调则即时裁决。回调须同步、有界且返回内存在本次调用中稳定，异常、坏文本或超量拒绝授权。既有Authorization.ResolveRoles与管理角色共同参与同角色两层权限求交。

RoleOptions默认限制256角色、全目录8192映射及每段4096严格UTF8字节。配置低频串行提交，稳定授权不扫描整图；身份/端点正文在快照构造时编码，响应复制独占正文。Auditing开启后，映射方法成功/失败产生RoleMappingRuleChangedAuditEventType，RoleSet增删产生AuditUpdateMethodEventType，保留方法、输入、实际状态、认证主体与AuditEntryId；宿主直接配置不冒充远端Call。

## 可运行例子

```powershell
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart -c Release -f net10.0 -- security-pki ./sample-output/roles-example/pki
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart -c Release -f net10.0 -- roles-roundtrip opc.tcp://127.0.0.1:48551/roles SignAndEncrypt ./sample-output/roles-example/pki
```

[SampleRoles](../samples/TGateway.OpcUa.QuickStart/SampleRoles.cs)通过真实加密用户名会话验证八方法、六属性、两开关、原会话撤权/恢复与删除，关闭JSON反射也可运行。
