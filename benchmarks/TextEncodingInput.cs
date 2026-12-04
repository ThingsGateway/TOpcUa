namespace TGateway.OpcUa.Benchmarks;

/// <summary>
/// 固定文本模式和双方输入，显式保存规范允许的空数组归一结果，不能从被测输出反推预期。
/// </summary>
public sealed record TextEncodingInput(string Format, BuiltInBinaryInput Value, BuiltInBinaryInput Expected)
{
    /// <summary>
    /// 三段身份同时保留编码模式、内置类型和形状，报告不能把不同模式合并为一次覆盖。
    /// </summary>
    public override string ToString() => Format + "." + Value.Name;
}
