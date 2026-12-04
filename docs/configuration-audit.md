# 配置专用审计

宿主在创建 `UaServer` 时显式设置 `Auditing = true`，再启用 `EnableServerConfiguration`。标准事件和专用字段由 `schema/ConditionModel.xml` 与标准身份源生成，直接安装到 AddressSpace；运行时不加载 XML、不使用反射。`Auditing` 是初始化配置。

| 事件 | 触发条件 | 专用字段 |
| --- | --- | --- |
| `CertificateUpdateRequestedAuditEventType` | 每次实际 `UpdateCertificate` 调用，包括参数错误和授权拒绝 | 继承的方法、输入、准确状态及身份 |
| `TrustListUpdateRequestedAuditEventType` | 每次实际 `CloseAndUpdate`、`AddCertificate`、`RemoveCertificate` 调用 | 继承的方法、输入、准确状态及身份 |
| `CertificateUpdatedAuditEventType` | 提交成功且生效证书正文实际改变 | `CertificateGroup`、`CertificateType` |
| `TrustListUpdatedAuditEventType` | 提交成功且生效目录正文实际改变 | `TrustListId` |
| `ConfigurationUpdatedAuditEventType` | 配置文件实际验证/应用结果；延迟更新在真实应用时报告成功 | `OldVersion`、`NewVersion` |

前四种事件继承 `AuditUpdateMethodEventType`，配置文件事件按标准直接继承 `AuditEventType`。可在 Server 的 EventNotifier 建立事件监控项，以 `OfType(AuditEventType)` 接收上述全部审计，或按各专用类型筛选。专用字段的 `SimpleAttributeOperand.TypeDefinitionId` 必须使用其声明类型，例如 `UaNodeIds.TrustListUpdatedAuditEventType` 与路径 `TrustListId`。ConfigurationFile 的版本字段是 VersionTime/UInt32；文件正文不进入事件参数，重启恢复不伪造已消失的远端身份，详见[配置文件](configuration-file.md)。

请求事件的 SourceNode 是实际调用对象：配置根或真实 TrustList。当前事务由 `ApplyChanges` 生效，其 Updated 事件使用配置根、实际 ApplyChanges 方法、提交者、应用 URI 与该次 RequestHeader.AuditEntryId。可信本地 `ApplyChanges` 不虚构远端用户或关联。一次组合提交分别报告实际改变的证书和目录。

`InputArguments` 保留公开材料，PrivateKey、Nonce 及超出标准签名的额外参数均置为空 Variant。私钥不会进入事件或控制台。失败的 Apply、取消、仅暂存、重复添加和相同证书均不报告 Updated；CSR、Cancel 和普通管理方法仍保留通用方法审计。

服务端只在配置提交成功并退出配置门后报告生效事件。审计关闭时不创建事件正文，也不为审计比较完整证书/目录。Server 到配置根、配置根到真实 TrustList 的事件关系参与安装及原模型复核；用户管理先启用时仍补齐共享根之间的新关系。

在项目根运行完整例子，使用新的证书目录：

```powershell
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart -c Release -f net10.0 -- security-pki ./sample-output/configuration-audit-example/pki
python -B eng/run_dotnet.py run --project samples/TGateway.OpcUa.QuickStart -c Release -f net10.0 -- configuration-audit-roundtrip opc.tcp://127.0.0.1:48564/audit SignAndEncrypt ./sample-output/configuration-audit-example/pki
```

[示例源码](../samples/TGateway.OpcUa.QuickStart/SampleConfigurationAudit.cs)展示真实订阅、暂存无生效事件、取消、证书与目录组合提交、准确关联、专用字段及新证书连接。目标框架为 net10.0，支持可选策略参数。
