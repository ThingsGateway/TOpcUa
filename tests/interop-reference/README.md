# 独立进程互操作

该目录的 OfficialHost 是验证工具，只引用冻结参考仓库的 Client、Server、Core、Types、Configuration 等项目。它没有引用新驱动或 Foundation。`../interop-independent/IndependentHost` 只引用新驱动，由新 Client 发送请求；两个宿主没有共享 codec、模型对象或进程内桥接。

原始官方参考应用的启动方式见[参考应用工具](../reference-apps/README.md)。

在项目根目录运行：

```powershell
python eng/verify_interop.py
```

默认顺序验证两个组合，任一失败即停止并保留证据：

| 客户端 | 服务端 | 验证内容 |
| --- | --- | --- |
| 官方底层服务客户端 / net10 | 新 QuickStart Server / net10 | 发现、匿名会话、混合 Read、Write 回读、方法元数据、Int64 Call、关闭 |
| 新 Client / net10 | 官方 StandardServer / net10 | 发现、会话、按 URI 解析命名空间、浏览、类型/权限错误、范围读写、方法元数据、混合 Call 及故障恢复、线上复杂模型发现/写回、关闭 |

只运行反向或正向时使用：

```powershell
python eng/verify_interop.py --direction independent-client
python eng/verify_interop.py --direction official-client
python eng/verify_interop.py --direction independent-client --client-mode aot
python eng/verify_interop.py --client-mode all
python eng/verify_interop.py --security all --client-mode all --session-client
python eng/verify_interop.py --security all --policy all --client-mode all --session-client
```

默认仍为 None / Anonymous、JIT；`--client-mode aot` 发布并实际执行 net10 的 win-x64 新 Client，`all` 同时覆盖两种模式，官方宿主保持 JIT。

`--security Sign`、`SignAndEncrypt` 或 `all` 启用安全模式，策略省略时为 Basic256Sha256。`--policy` 接受 Basic256Sha256、Aes128_Sha256_RsaOaep、Aes256_Sha256_RsaPss 或 `all`；每组清单记录实际策略 URI 对应的名称。安全模式下，`--client-mode` 同时决定独立 Client 和独立 Server 的执行模式；单策略在 net10 的两个安全模式、JIT/AOT 和双方向共 8 组。每组均核对应用证书、所选 PKCS1/PSS 会话签名与原 Token 到期后的业务，反向仍执行全部方法/范围/复杂类型断言。双身份和信任目录由官方验证宿主独立生成，双方从 DER/PFX 加载各自所有的对象，不写系统信任库。

`--session-client` 额外运行官方 `DefaultSessionFactory` 高层 Session 客户端，检查证书/应用签名、命名空间装载、保活、跨 Token 期限读取和关闭。配合 `--security all --client-mode all`，单策略共 12 组；再加 `--policy all` 则为三策略共 36 组。高层客户端验证单独记为 `official-session-client`，不把底层 `TransportChannel` 成功替代 Session 验证。None 的默认入口为两个 JIT/三个 JIT+AOT 组合。

`--session-subscriptions` 同时使用官方 V2 和 Classic 两种自动 Publish 引擎，分别创建真实监控项、写入新值并检查通知、自动确认、保活及删除。此选项使用官方 `ManagedSessionFactory`，由 ManagedSession 协调服务准入和订阅恢复。再加 `--session-recovery` 时，两种引擎都执行在线重连与关闭旧通道后的重连，并检查恢复后的新值和远端资源身份。匿名 Sign 按规范重建 Session，其它合法身份和模式保持原 Session；没有手工 Publish 消费通知。

只运行上述高层流程可以使用 `--direction official-session-client`。以下命令执行三个策略与两个消息模式，使用匿名身份；用户名和证书身份分别增加 `--identity UserName`、`--identity Certificate`：

```powershell
python eng/verify_interop.py --direction official-session-client --security all --policy all --session-subscriptions --session-recovery
```

原始服务的 `--session-recovery` 另行核对认证 Token、订阅及未确认消息保持，以及匿名 Sign 跨通道恢复的准确拒绝。`--subscription-transfer` 核对新 Session 接管、旧所有者退出、保留的重传与真实后继通知；`--event-services` 核对字段选择、过滤、过滤器修改及事件身份；`--history-services` 核对历史更新、原始/修改分页、指定时刻、历史事件及全部 37 个聚合函数。这些选项要求显式安全模式，分别保留结果字段。可组合执行双向原始服务及高层流程：

```powershell
python eng/verify_interop.py --security all --policy all --identity UserName --session-recovery --subscription-transfer --session-subscriptions --event-services --history-services
```

`--node-management-services` 在两个原始服务方向创建对象和 Int32 变量，检查九项属性、错误类型与合法写入、重复引用拒绝、单向/双向删除引用、注册标识的实际解析、注销及删除后的读回。官方验证模型只在此选项开启时通过公开 `AllowNodeManagement` 启用管理服务。None 和显式安全模式均可使用；高层 Session 方向不执行此专项。

`--query-services` 检查 `QueryFirst`、`QueryNext` 及释放查询游标准确返回 `BadServiceUnsupported`，每次拒绝后都用原 Session 读取业务值。它检查无查询引擎时的协议行为，不表示具备正向查询功能。新 Server 的 `MaxQueryContinuationPoints` 保持为零。

```powershell
python eng/verify_interop.py --security all --policy all --identity Certificate --node-management-services --query-services
python eng/verify_interop.py --node-management-services --query-services
```

`--identity UserName` 在显式安全模式下增加用户名维度，匿名仍为默认。两侧分别声明公开验收凭据，官方底层处理器和高层 Session 实际加密密码；服务器精确验证解密后的 UTF-8 字节。官方长密码自动使用 RSAEncryptedSecret，新 Client 使用传统 RSA 格式，两个方向分别覆盖。运行器要求身份处理及双方密码验证完成记录，不能只靠连接成功通过。完整入口为：

```powershell
python eng/verify_interop.py --security all --policy all --identity UserName --session-client --client-mode all
```

用户名同样为 36 组，包含 net10 的新侧 JIT/原生进程。`--identity Certificate` 使用隔离目录中的独立用户证书和用户信任配置，分别核对证书证明及服务器实际接受的身份；原始方向另含错误算法、错误签名、重放证明或未受信用户证书的拒绝。用户身份与应用证书分别管理，不以受信应用自动授予用户证书信任。

官方底层路径还由 `OfficialSessionLifecycle.VerifyAsync` 验证未激活会话不能 Read、正确认证仍可 CloseSession、关闭后旧认证无效、超时首个/后续状态、直接创建回收到期会话，以及同通道重建后保持 44.5 的业务值。反向新 Client 验证关闭清认证和同通道重新打开；官方 Server 短期限到期没有由该反向流程验证。原始坏帧和人为延迟响应仍由测试自有对端单列，不冒充官方 API 注入。

官方宿主核对实际加载 DLL 与隔离源码构建的 SHA256，Session 路径还核对 Client 程序集；新进程的 JIT 分支核对实际库，原生分支核对正在执行的 EXE 并要求不支持动态代码。标准状态、属性、类型和引用均使用各自实现的具名常量，业务节点使用命名空间 URI 加字符串标识。

官方测试模型由 `InteropNodeManager` 通过异步 NodeManager 工厂独立安装：可写 Double `Setpoint=42.5`、只读 UInt64 `ReadOnlyCounter=ulong.MaxValue`、可写 Int32 `Array=[10,20,30,40]`。新 Client 从 NamespaceArray 查找 `urn:TGateway.OpcUa:ReferenceModel`，检查操作结果和写后值，不假设业务索引。

方法模型包含 Calculator 对象、Add/Disabled 方法和只读成功调用计数。新 Client 先浏览并读取 InputArguments/OutputArguments 的全部六项声明，再验证 Int64 求和、UInt64 极值、参数数量/类型/秩、错误对象/方法、不可执行及逐输入错误。混合批次的 8 个拒绝项不增加计数，空 Call 的服务故障后仍可成功调用并独立读回计数。net10 的 JIT 和真实原生进程均执行这些检查。

Complex 对象下的 Packet 包含 ReadingType、SelectionType、可选 PacketType 及嵌套数组。新 Client 先读取变量类型，再在线装载全部定义；初始值和三次修改覆盖可选缺省/null/空、Union 的四个状态、结构数组 null/空/非空、未知扩展对象与快照不变性。写回必须由官方解码器恢复容器，并通过独立字段/掩码检查才增加只读 WriteCount；两个错误写入保持计数 0，三个合法写入依次为 1/2/3。模型不进入新客户端生成输入。

每次运行在任务目录 `verification/interop-<时间>-<随机值>/` 保存清单、源码输入快照、构建日志、唯一 binlog、两侧日志和该轮 PKI；原生模式另保存实际发布物及其摘要。端口由当前任务选择；官方服务器在标准输入关闭后调用 StopAsync，退出码必须为 0。安全矩阵的独立 Server 也在标准输入关闭后正常释放，清单要求零退出且未强制终止。None 旧正向 QuickStart Server 保留进程终止收尾，不能算作优雅停止证据。

执行前的 `expectedDirections` 固定全部组合及字段，结束后 `matrixValidation` 核对唯一身份集合、实际两侧框架/执行方式、策略/模式、客户端结果和清理合同。缺失、重复、同数量替换、误标、失败及异常清理都不能记作整批通过；官方 DLL 和输入源码也在结束时再次核对。

正常构建生产库或独立 solution 不要求参考 checkout。互操作命令需要本地参考仓库处于冻结的干净提交，脚本不修改其受版本控制源码。生产项目不引用这些验证宿主或官方 SDK。
