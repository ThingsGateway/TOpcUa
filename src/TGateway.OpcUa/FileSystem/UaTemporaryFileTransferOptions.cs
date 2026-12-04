using System;

namespace TGateway.OpcUa;

/// <summary>
/// 一个临时传输对象的静态身份、原会话配额及处理期限，生成前完成验证。
/// </summary>
public sealed record UaTemporaryFileTransferOptions
{
    /// <summary>根对象及临时文件身份所在的已注册命名空间。</summary>
    public string NamespaceUri { get; init; } = "urn:TGateway.OpcUa:TemporaryFiles";

    /// <summary>父Object下可浏览的传输名称，同一命名空间内不可重名。</summary>
    public string Name { get; init; } = "Transfer";

    /// <summary>传输根通过HasComponent归属的父Object。</summary>
    public UaNodeId ParentNodeId { get; init; } = UaNodeIds.Server;

    /// <summary>包含生成和关闭在途的实际文件流上限。</summary>
    public int MaximumOpenFiles { get; init; } = 256;

    /// <summary>每个逻辑会话在本传输对象中的实际流上限。</summary>
    public int MaximumOpenFilesPerSession { get; init; } = 32;

    /// <summary>单次文件Read/Write的最大ByteString字节数。</summary>
    public int MaximumByteStringLength { get; init; } = 65536;

    /// <summary>生成文件与后继写入的最大字节数，不缓存整个文件实现限制。</summary>
    public long MaximumFileSize { get; init; } = 256L * 1024 * 1024;

    /// <summary>两次有效文件方法之间的空闲期限；生成和服务器正在执行的I/O不计算客户端空闲。</summary>
    public TimeSpan ClientProcessingTimeout { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>根、方法及临时文件继承的角色和安全限制，安装时固定可变数组。</summary>
    public UaNodeOptions? NodeOptions { get; init; }

    /// <summary>无效身份或预算先于生成回调和模型变更拒绝。</summary>
    internal void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(NamespaceUri);
        _ = UaFilePath.Child(string.Empty, Name);
        if (ParentNodeId.IsNull) throw new ArgumentException("A temporary transfer parent object is required.", nameof(ParentNodeId));
        ArgumentOutOfRangeException.ThrowIfLessThan(MaximumOpenFiles, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaximumOpenFiles, ushort.MaxValue);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaximumOpenFilesPerSession, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaximumOpenFilesPerSession, MaximumOpenFiles);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaximumByteStringLength, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaximumByteStringLength, 16 * 1024 * 1024);
        ArgumentOutOfRangeException.ThrowIfNegative(MaximumFileSize);
        if (ClientProcessingTimeout < TimeSpan.FromMilliseconds(10) || ClientProcessingTimeout > TimeSpan.FromDays(1))
            throw new ArgumentOutOfRangeException(nameof(ClientProcessingTimeout), "The client processing timeout must be between 10 milliseconds and one day.");
    }
}
