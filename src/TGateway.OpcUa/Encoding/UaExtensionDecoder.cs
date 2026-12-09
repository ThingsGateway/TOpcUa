namespace TGateway.OpcUa;

/// <summary>
/// 在有界扩展正文内同步读取独立模型，通常直接使用源生成的协议读取方法。
/// </summary>
public delegate T UaExtensionDecoder<T>(ref UaBinaryReader reader) where T : IUaEncodable;
