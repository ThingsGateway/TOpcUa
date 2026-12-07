using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>通过真实生成的参数模型记录编码次数，识别容量预检提前执行或冻结业务正文。</summary>
internal sealed class ExtensionArrayModelProbe : IUaEncodable
{
    /// <summary>由测试持有并在两次发送间修改，编码器只借用本次稳定状态。</summary>
    internal Argument Model { get; } = new() { Name = "first", DataType = UaNodeIds.String };

    /// <summary>仅统计实际进入模型编码的次数，不借助日志或运行时反射。</summary>
    internal int Calls { get; private set; }

    /// <summary>保持标准参数模型的扩展身份，使结果可经正常协议入口解码。</summary>
    public uint BinaryEncodingId => UaBinaryEncodingIds.Argument;

    /// <summary>记录每次真实执行并沿用生成编码器的字段、配额和递归规则。</summary>
    public void Encode(ref UaBinaryWriter writer)
    {
        Calls++;
        Model.Encode(ref writer);
    }
}
