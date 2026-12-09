namespace TGateway.OpcUa.PerformanceLauncher;

/// <summary>文本输入保留编码模式和规范允许的空数组预期，供原负载参数源使用。</summary>
internal sealed record TextEncodingInput(string Format, BuiltInBinaryInput Value, BuiltInBinaryInput Expected)
{
    /// <summary>RawData 的非空 DataValue 需要外部载荷类型，因此原目录仅保留其编码操作。</summary>
    public bool RequiresMetadata => Format == "JsonRawData" && Value.Candidate.Type == UaBuiltInType.DataValue
        && Value.Candidate.Value != null && (!Value.Candidate.IsArray || ((System.Array)Value.Candidate.Value).Length != 0);

    /// <summary>完整参数身份同时包含编码模式、类型和形状。</summary>
    public override string ToString() => Format + "." + Value.Name;
}
