using System;

namespace TGateway.OpcUa.PerformanceLauncher;

/// <summary>为原文本操作准备本库命名空间、模式和完整正文。</summary>
internal sealed partial class BuiltInTextBenchmarks
{
    /// <summary>文本上下文与原参数源使用同一 URI 和配额，编码只在准备阶段执行一次。</summary>
    internal void Prepare()
    {
        var servers = new[] { "urn:benchmark:server:local", "urn:benchmark:server:one", "urn:benchmark:server:two", "urn:benchmark:server:remote" };
        _textContext = new UaTextEncodingContext(new[] { UaBinarySchema.UaNamespaceUri, ModelUri }, servers, _limits);
        _candidateOptions = Input.Format switch
        {
            "JsonCompact" => UaJsonEncodingOptions.Compact,
            "JsonVerbose" or "Xml" => UaJsonEncodingOptions.Verbose,
            "JsonRawData" => UaJsonEncodingOptions.RawData,
            _ => throw new InvalidOperationException("Unsupported text workload format.")
        };
        _encoded = FoundationEncode();
    }
}
