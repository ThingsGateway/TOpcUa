using System;

namespace TGateway.OpcUa;

/// <summary>标准声音正文及来源元数据，安装时复制字节，宿主修改原缓冲不会改变已发布事件。</summary>
public sealed record UaAlarmSound
{
    /// <summary>按AudioDataType传输的二进制声音，不在驱动中解码或播放。</summary>
    public ReadOnlyMemory<byte> Data { get; init; }
    /// <summary>声音所属列表的标识，未提供时保持标准空字符串值。</summary>
    public string? ListId { get; init; }
    /// <summary>声音发布机构标识，不作为安全或信任判断依据。</summary>
    public string? AgencyId { get; init; }
    /// <summary>列表版本标识与音频正文分别保留。</summary>
    public string? VersionId { get; init; }
}
