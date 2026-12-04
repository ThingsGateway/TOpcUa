using System;
using System.Text.Json.Serialization;

namespace TGateway.OpcUa.QuickStart;

/// <summary>示例持久记录包含生效文件、候选及回滚文件，只通过源生成JSON上下文读写。</summary>
internal sealed record SampleConfigurationFileState
{
    /// <summary>完整标准文件独归本记录，后继更新不修改已有快照。</summary>
    public required byte[] Active { get; init; }
    /// <summary>待确认更新保留旧文件，确认成功后才删除。</summary>
    public byte[]? Previous { get; init; }
    /// <summary>已验证且目标已合并的候选文件，应用不能重新解释其它未选内容。</summary>
    public byte[]? Candidate { get; init; }
    /// <summary>准确身份及就绪状态与文件内容一起原子保存。</summary>
    public UaPendingConfigurationUpdate? Pending { get; init; }
    /// <summary>已完成身份的有限回执保证重建提供者后重复确认或回滚仍幂等。</summary>
    public Guid LastConfirmedId { get; init; }
    /// <summary>最近一次成功回滚的准确身份，不允许回滚已确认事务。</summary>
    public Guid LastRevertedId { get; init; }
    /// <summary>真实成功提交时间，验证或暂存不会提前改变。</summary>
    public DateTime LastUpdateTimeUtc { get; init; }
}

/// <summary>即使全局禁用JSON反射，配置持久记录仍有完整静态序列化入口。</summary>
[JsonSerializable(typeof(SampleConfigurationFileState))]
internal partial class SampleConfigurationFileJson : JsonSerializerContext;
