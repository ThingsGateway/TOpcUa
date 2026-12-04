namespace TGateway.OpcUa;

/// <summary>
/// 编译期生成的编码入口，不依赖反射、动态委托或运行时代码生成。
/// </summary>
public interface IUaEncodable
{
    /// <summary>
    /// 零命名空间下的 BinaryEncoding 节点编号。
    /// </summary>
    uint BinaryEncodingId { get; }

    /// <summary>
    /// 仅写入结构正文，类型编号由外层服务或 ExtensionObject 承载。
    /// </summary>
    void Encode(ref UaBinaryWriter writer);
}
