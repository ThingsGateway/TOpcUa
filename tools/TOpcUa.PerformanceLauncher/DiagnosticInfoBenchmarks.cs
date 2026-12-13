using System;

namespace TOpcUa.PerformanceLauncher;

/// <summary>为缺失、空、完整字段和嵌套诊断建立本库输入。</summary>
internal sealed partial class DiagnosticInfoBenchmarks
{
    /// <summary>嵌套层数和所有字段沿用原负载，解码正文在准备阶段固定。</summary>
    internal void Prepare()
    {
        _value = Shape == "Empty" ? new UaDiagnosticInfo() : null;
        if (Shape is "Fields" or "Nested")
        {
            for (var index = 0; index < (Shape == "Nested" ? NestedDepth : 1); index++)
                _value = new UaDiagnosticInfo
                {
                    SymbolicId = index,
                    NamespaceUri = index + 1,
                    Locale = index + 2,
                    LocalizedText = index + 3,
                    AdditionalInfo = "Diagnostic 中文/🙂 " + index,
                    InnerStatusCode = UaStatusCodes.BadTypeMismatch,
                    InnerDiagnosticInfo = _value
                };
        }
        else if (Shape is not ("Absent" or "Empty")) throw new InvalidOperationException("Unknown diagnostic workload shape.");
        _encoded = FoundationEncode().ToArray();
    }
}
