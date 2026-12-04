using System;

namespace TGateway.OpcUa;

/// <summary>
/// 每代FFDHE私钥的原生所有权，两种提供程序只交付公开值和当前调用独占的原始秘密。
/// </summary>
internal interface IUaFfdheKey : IDisposable
{
    /// <summary>
    /// 借用固定384字节大端公开值，释放私钥不改写已发布的公共内容。
    /// </summary>
    ReadOnlyMemory<byte> PublicKey { get; }

    /// <summary>
    /// 验证对端公开值后返回独占的固定宽度秘密，由调用方在派生结束后清零。
    /// </summary>
    byte[] Agree(ReadOnlySpan<byte> peer);
}
