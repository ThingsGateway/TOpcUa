using System;
using System.Buffers;
using System.IO;
using System.Linq;

using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Running;

namespace TOpcUa.Benchmarks;

/// <summary>
/// 运行明确选择的对照工作负载，将命令行过滤、统计与报告设置交给 BenchmarkDotNet。
/// </summary>
internal static class Program
{
    /// <summary>
    /// LocalizedText掩码中语言与文本同时存在，两个空字符串仍分别编码各自的零长度。
    /// </summary>
    private const byte PresentLocaleAndTextMask = 3;

    /// <summary>
    /// 透传调用方参数，子构建固定为NET10并复用被测库快照，禁止触发依赖项目的打包或混淆。
    /// </summary>
    private static int Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--validate-builtins")
        {
            return ValidateBuiltIns();
        }
        if (args.Length == 1 && args[0] == "--validate-text")
        {
            return ValidateText();
        }

        var artifacts = Environment.GetEnvironmentVariable("OPCUA_ARTIFACTS")
            ?? throw new InvalidOperationException("Run benchmarks through eng/run_dotnet.py to isolate build outputs.");
        var logs = Path.GetFullPath(Path.Combine(artifacts, "..", "logs"));
        var hostTargets = Environment.GetEnvironmentVariable("OPCUA_BENCHMARK_HOST_TARGETS")
            ?? throw new InvalidOperationException("The benchmark host reference hook is not configured.");
        if (!File.Exists(hostTargets))
        {
            throw new FileNotFoundException("The benchmark host reference hook was not found.", hostTargets);
        }

        var candidate = Environment.GetEnvironmentVariable("OPCUA_CANDIDATE_ASSEMBLY")
            ?? throw new InvalidOperationException("The frozen candidate runtime is not configured.");
        if (!File.Exists(candidate))
        {
            throw new FileNotFoundException("The frozen candidate runtime was not found.", candidate);
        }

        Directory.CreateDirectory(logs);
        var job = Job.Default
            .WithArguments(new[]
            {
                new MsBuildArgument("-p:OpcUaArtifacts=" + artifacts),
                new MsBuildArgument("-p:RestoreFallbackFolders=" + Environment.GetEnvironmentVariable("OPCUA_RESTORE_FALLBACK")),
                new MsBuildArgument("-p:CustomBeforeMicrosoftCommonTargets=" + hostTargets),
                new MsBuildArgument("-p:UaBenchmarkRuntimeDll=" + candidate),
                new MsBuildArgument("-p:OtherTargetFrameworks=net10.0"),
                new MsBuildArgument("-p:GeneratePackageOnBuild=false"),
                new MsBuildArgument("-p:SmartAssemblyIsEnabled=false"),
                new MsBuildArgument("-bl:" + Path.Combine(logs, "{}.binlog"))
            })
            .DontEnforcePowerPlan()
            .AsMutator();
        var config = DefaultConfig.Instance.AddJob(job).AddFilter(new EncodingInputFilter())
            .WithOrderer(new BenchmarkReportOrderer());
        var summaries = BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args, config).ToArray();
        return summaries.Length > 0 && summaries.All(summary => !summary.HasCriticalValidationErrors
            && summary.Reports.All(report => report.Success)) ? 0 : 1;
    }

    /// <summary>
    /// 在创建大量基准子进程前验证全部内置负载；此入口只证明正确性，不产生性能结论。
    /// </summary>
    private static int ValidateBuiltIns()
    {
        var count = 0;
        foreach (var input in BuiltInBinaryInputs.Create())
        {
            new BuiltInBinaryBenchmarks { Input = input }.Setup();
            count++;
        }

        foreach (var shape in new[] { "Absent", "Empty", "Fields", "Nested" })
        {
            new DiagnosticInfoBenchmarks { Shape = shape }.Setup();
            count++;
        }

        VerifyEmptyLocalizedTextBoundary();
        Console.WriteLine($"PASS: {count} built-in Binary input identities; exact independent wire bytes, complete values, dimensions and owned decoded bodies.");
        return 0;
    }

    /// <summary>
    /// 完整枚举每种文本模式和内置形状，保留全部失败身份，不以首个异常截断剩余覆盖。
    /// </summary>
    private static int ValidateText()
    {
        var count = 0;
        var failed = 0;
        foreach (var input in new BuiltInTextBenchmarks().Inputs)
        {
            count++;
            try
            {
                new BuiltInTextBenchmarks { Input = input }.Setup();
                Console.WriteLine("TextPreflight: PASS " + input);
                if (input.RequiresMetadata)
                    Console.WriteLine("TextBaselineLimitation: " + input + "; encode comparison only; decoding the inner DataValue requires external payload metadata.");
            }
            catch (Exception exception)
            {
                failed++;
                Console.WriteLine("TextPreflight: FAIL " + input + ": " + exception);
            }
        }
        Console.WriteLine($"TextPreflight: total={count}; passed={count - failed}; failed={failed}");
        return failed == 0 ? 0 : 1;
    }

    /// <summary>
    /// 保留官方公共模型无法对等表达的空文本边界，以独立黄金字节验证，不能将归一化后的正文混为配对性能。
    /// </summary>
    private static void VerifyEmptyLocalizedTextBoundary()
    {
        var candidate = new UaVariant(UaBuiltInType.LocalizedText, new UaLocalizedText(string.Empty, string.Empty));
        var candidateBuffer = new ArrayBufferWriter<byte>();
        var candidateWriter = new UaBinaryWriter(candidateBuffer);
        candidateWriter.WriteVariant(candidate);
        var expectedCandidate = new byte[] { (byte)UaBuiltInType.LocalizedText, PresentLocaleAndTextMask, 0, 0, 0, 0, 0, 0, 0, 0 };
        var candidateReader = new UaBinaryReader(candidateBuffer.WrittenSpan);
        var decoded = candidateReader.ReadVariant();
        candidateReader.EnsureEnd();
        if (!candidateBuffer.WrittenSpan.SequenceEqual(expectedCandidate) || !UaValueOperations.ContentEquals(candidate, decoded))
        {
            throw new InvalidOperationException("Empty LocalizedText fields did not preserve their independent presence and zero lengths.");
        }

        var official = Opc.Ua.Variant.From(new Opc.Ua.LocalizedText(string.Empty, string.Empty));
        var officialBuffer = new ArrayBufferWriter<byte>();
        var context = Opc.Ua.ServiceMessageContext.CreateEmpty(new BenchmarkTelemetry());
        using (var writer = new Opc.Ua.BinaryEncoder(officialBuffer, context))
        {
            writer.WriteVariant(null, official);
        }

        if (!official.GetLocalizedText().IsNull || !officialBuffer.WrittenSpan.SequenceEqual(new byte[] { (byte)UaBuiltInType.LocalizedText, 0 }))
        {
            throw new InvalidOperationException("The frozen official LocalizedText normalization contract changed.");
        }

        Console.WriteLine("BuiltinBaselineLimitation: LocalizedText.EmptyFields; the frozen official public model normalizes empty locale and text to null; no equivalent paired measurement.");
    }
}
