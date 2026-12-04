using System;
using System.Text.Json.Serialization;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// Part 5/20 FileType.Open的Byte位掩码，读写可组合，清空和末尾定位分别改变打开行为。
/// </summary>
[Flags]
[JsonConverter(typeof(JsonStringEnumConverter<UaFileOpenMode>))]
public enum UaFileOpenMode : byte
{
    /// <summary>
    /// 允许通过本句柄读取文件内容。
    /// </summary>
    Read = (byte)OpenFileMode.Read,
    /// <summary>
    /// 允许通过本句柄写入文件，写打开与其它任何打开互斥。
    /// </summary>
    Write = (byte)OpenFileMode.Write,
    /// <summary>
    /// 写打开成功时清空已有内容，仅与Write共同使用。
    /// </summary>
    EraseExisting = (byte)OpenFileMode.EraseExisting,
    /// <summary>
    /// 打开后将当前位置设为文件末尾，后续SetPosition仍可定位。
    /// </summary>
    Append = (byte)OpenFileMode.Append
}
