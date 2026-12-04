using System;
using System.Buffers;

using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;

namespace TGateway.OpcUa.Benchmarks;

/// <summary>
/// DiagnosticInfo不属于合法Variant正文，单独对照缺失、空、完整字段及递归诊断的成本。
/// </summary>
[MemoryDiagnoser]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
public class DiagnosticInfoBenchmarks
{
    /// <summary>
    /// 嵌套负载包含四级明确索引和错误，不用重复空节点代表真实递归诊断。
    /// </summary>
    private const int NestedDepth = 4;

    /// <summary>
    /// 缓冲破坏只用于计量前的所有权检查，不进入正式采样。
    /// </summary>
    private const byte SourcePoison = 0xA5;

    /// <summary>
    /// 新库输入保留字段存在位与诊断链，计量时不重新创建测试数据。
    /// </summary>
    private UaDiagnosticInfo? _value;

    /// <summary>
    /// 官方输入使用独立节点，避免一侧通过共享可变输入影响另一侧。
    /// </summary>
    private Opc.Ua.DiagnosticInfo? _official;

    /// <summary>
    /// 共用已逐字节核对的线格式，包含所有嵌套正文。
    /// </summary>
    private byte[] _encoded = null!;

    /// <summary>
    /// 官方上下文与新库采用相同的字节数和递归预算。
    /// </summary>
    private Opc.Ua.ServiceMessageContext _context = null!;

    /// <summary>
    /// 解码边界保留生产默认配额，不单独放宽基准限制。
    /// </summary>
    private readonly UaEncodingLimits _limits = new();

    /// <summary>
    /// 缺失与空诊断在线上具有相同规范表示，仍单列两种真实调用入口。
    /// </summary>
    [Params("Absent", "Empty", "Fields", "Nested")]
    public string Shape { get; set; } = null!;

    /// <summary>
    /// 构建双方独立字段，并在计量外核对规范正文、所有字段、嵌套长度和来源所有权。
    /// </summary>
    [GlobalSetup]
    public void Setup()
    {
        BenchmarkReference.Verify();
        _context = Opc.Ua.ServiceMessageContext.CreateEmpty(new BenchmarkTelemetry());
        _context.MaxArrayLength = _limits.MaxArrayLength;
        _context.MaxMessageSize = _limits.MaxMessageLength;
        _context.MaxStringLength = _limits.MaxByteStringLength;
        _context.MaxByteStringLength = _limits.MaxByteStringLength;
        _context.MaxEncodingNestingLevels = _limits.MaxDepth;
        _value = null;
        _official = null;
        if (Shape == "Empty")
        {
            _value = new UaDiagnosticInfo();
            _official = new Opc.Ua.DiagnosticInfo();
        }
        else if (Shape is "Fields" or "Nested")
        {
            var depth = Shape == "Nested" ? NestedDepth : 1;
            for (var index = 0; index < depth; index++)
            {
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
                _official = new Opc.Ua.DiagnosticInfo
                {
                    SymbolicId = index,
                    NamespaceUri = index + 1,
                    Locale = index + 2,
                    LocalizedText = index + 3,
                    AdditionalInfo = "Diagnostic 中文/🙂 " + index,
                    InnerStatusCode = Opc.Ua.StatusCodes.BadTypeMismatch,
                    InnerDiagnosticInfo = _official
                };
            }
        }
        else if (Shape != "Absent")
        {
            throw new InvalidOperationException("Unknown diagnostic benchmark shape: " + Shape);
        }

        var officialBytes = OfficialEncode();
        if (!officialBytes.Span.SequenceEqual(FoundationEncode().Span))
        {
            throw new InvalidOperationException("Diagnostic benchmark wire bytes differ: " + Shape);
        }

        _encoded = officialBytes.ToArray();
        var candidate = FoundationDecode();
        var official = OfficialDecode();
        VerifyValues(candidate, official);
        Array.Fill(_encoded, SourcePoison);
        VerifyValues(candidate, official);
        officialBytes.Span.CopyTo(_encoded);
    }

    /// <summary>
    /// 官方编码包含诊断链和独占最终缓冲，不添加人为复制。
    /// </summary>
    [Benchmark(Baseline = true)]
    [BenchmarkCategory("Encode")]
    public ReadOnlyMemory<byte> OfficialEncode()
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Opc.Ua.BinaryEncoder(buffer, _context);
        writer.WriteDiagnosticInfo(null, _official);
        return buffer.WrittenMemory;
    }

    /// <summary>
    /// 新库采用相同初始容量，字段存在位和递归校验均保留。
    /// </summary>
    [Benchmark]
    [BenchmarkCategory("Encode")]
    public ReadOnlyMemory<byte> FoundationEncode()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer, _limits);
        writer.WriteDiagnosticInfo(_value);
        return buffer.WrittenMemory;
    }

    /// <summary>
    /// 官方直接返回独立诊断链，不经通用对象转换。
    /// </summary>
    [Benchmark(Baseline = true)]
    [BenchmarkCategory("Decode")]
    public Opc.Ua.DiagnosticInfo? OfficialDecode()
    {
        using var reader = new Opc.Ua.BinaryDecoder(_encoded, _context);
        return reader.ReadDiagnosticInfo(null);
    }

    /// <summary>
    /// 新库直接解码完整诊断链并检查没有尾随正文。
    /// </summary>
    [Benchmark]
    [BenchmarkCategory("Decode")]
    public UaDiagnosticInfo? FoundationDecode()
    {
        var reader = new UaBinaryReader(_encoded, _limits);
        var result = reader.ReadDiagnosticInfo();
        reader.EnsureEnd();
        return result;
    }

    /// <summary>
    /// 逐层检查全部七项元数据；规范零掩码允许由解码器表示为空引用或空诊断节点。
    /// </summary>
    private void VerifyValues(UaDiagnosticInfo? candidate, Opc.Ua.DiagnosticInfo? official)
    {
        var expected = _value;
        do
        {
            if (candidate?.SymbolicId != expected?.SymbolicId || candidate?.NamespaceUri != expected?.NamespaceUri
                || candidate?.Locale != expected?.Locale || candidate?.LocalizedText != expected?.LocalizedText
                || candidate?.AdditionalInfo != expected?.AdditionalInfo || candidate?.InnerStatusCode != expected?.InnerStatusCode
                || (official?.SymbolicId ?? -1) != (expected?.SymbolicId ?? -1)
                || (official?.NamespaceUri ?? -1) != (expected?.NamespaceUri ?? -1)
                || (official?.Locale ?? -1) != (expected?.Locale ?? -1)
                || (official?.LocalizedText ?? -1) != (expected?.LocalizedText ?? -1)
                || official?.AdditionalInfo != expected?.AdditionalInfo
                || (official?.InnerStatusCode.Code ?? UaStatusCodes.Good) != (expected?.InnerStatusCode ?? UaStatusCodes.Good))
            {
                throw new InvalidOperationException("Diagnostic benchmark lost a field or nested diagnostic: " + Shape);
            }

            expected = expected?.InnerDiagnosticInfo;
            candidate = candidate?.InnerDiagnosticInfo;
            official = official?.InnerDiagnosticInfo;
        }
        while (expected != null || candidate != null || official != null);
    }
}
