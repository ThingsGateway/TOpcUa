using System;

namespace TGateway.OpcUa;

/// <summary>
/// 一个provider相对条目的独立元数据，不公开后端物理路径或可变Stream。
/// </summary>
/// <param name="Path">以正斜杠分隔的规范相对路径，根为Empty。</param>
/// <param name="IsDirectory">条目是否为目录。</param>
/// <param name="Size">普通文件字节数，目录为零。</param>
/// <param name="Writable">provider及条目当前是否允许写入。</param>
/// <param name="LastModifiedTime">已知的UTC修改时刻。</param>
/// <param name="MimeType">可选内容类型，不根据文件内容进行逐次猜测。</param>
public sealed record UaFileSystemEntry(string Path, bool IsDirectory, ulong Size, bool Writable, DateTime LastModifiedTime, string? MimeType = null);
