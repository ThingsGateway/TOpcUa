using System;
using System.Collections.Generic;

namespace TGateway.OpcUa;

/// <summary>
/// 历史数据、事件与注释的显式能力声明；全部缺省为关闭，能力目录不代替逐节点权限。
/// </summary>
public sealed record UaHistoryCapabilities
{
    /// <summary>
    /// 支持读取数据历史，事件读取能力由独立标志说明。
    /// </summary>
    public bool AccessHistoryData { get; init; }
    /// <summary>
    /// 支持通过事件过滤器读取历史事件。
    /// </summary>
    public bool AccessHistoryEvents { get; init; }
    /// <summary>
    /// 支持仅在来源时间不存在时插入数据。
    /// </summary>
    public bool InsertData { get; init; }
    /// <summary>
    /// 支持仅替换已经存在的来源时间。
    /// </summary>
    public bool ReplaceData { get; init; }
    /// <summary>
    /// 支持按照来源时间执行插入或替换。
    /// </summary>
    public bool UpdateData { get; init; }
    /// <summary>
    /// 支持按时间范围删除原始数据。
    /// </summary>
    public bool DeleteRaw { get; init; }
    /// <summary>
    /// 支持删除指定来源时间的数据。
    /// </summary>
    public bool DeleteAtTime { get; init; }
    /// <summary>
    /// 支持新增具有独立事件身份的记录。
    /// </summary>
    public bool InsertEvent { get; init; }
    /// <summary>
    /// 支持按事件身份替换所选字段。
    /// </summary>
    public bool ReplaceEvent { get; init; }
    /// <summary>
    /// 支持按事件身份插入或替换。
    /// </summary>
    public bool UpdateEvent { get; init; }
    /// <summary>
    /// 支持按事件身份删除历史事件。
    /// </summary>
    public bool DeleteEvent { get; init; }
    /// <summary>
    /// 支持向变量的独立注释历史插入记录。
    /// </summary>
    public bool InsertAnnotation { get; init; }
    /// <summary>
    /// provider保留服务器时间，不通过当前时间补造旧记录的服务器时间。
    /// </summary>
    public bool ServerTimestampSupported { get; init; }
    /// <summary>
    /// provider的数据页上限；零表示没有额外限制，服务器仍使用自己的PageSize。
    /// </summary>
    public uint MaxReturnDataValues { get; init; }
    /// <summary>
    /// provider的事件页上限；零表示没有额外限制。
    /// </summary>
    public uint MaxReturnEventValues { get; init; }
    /// <summary>
    /// 明确支持的处理历史函数身份；服务器在启动时复制并验证，不借用可变清单。
    /// </summary>
    public IReadOnlyList<UaNodeId> AggregateFunctions { get; init; } = Array.Empty<UaNodeId>();
}
