using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TGateway.OpcUa.TransportBenchmarks;

namespace TGateway.OpcUa.Tests;

/// <summary>直接执行两方共用的计量器，确保预热不重复正式事件身份或改变采样数量。</summary>
[NonParallelizable]
public sealed class TransportMeasurementTests
{
    /// <summary>普通读取和事件发布使用同一连续序列，全部样本经过真实计量及输出阶段。</summary>
    [TestCase("Read")]
    [TestCase("Events")]
    [TestCase("Read", "Basic256Sha256", "Sign")]
    [TestCase("Read", "Aes256_Sha256_RsaPss", "SignAndEncrypt")]
    public async Task WarmupAndMeasurementKeepDistinctOperationIdentities(string workload, string policy = "None", string mode = "None")
    {
        const int operations = 1000;
        var input = Console.In;
        var output = Console.Out;
        using var commands = new StringReader("go\nreport\nclose\n");
        using var captured = new StringWriter(CultureInfo.InvariantCulture);
        await using var client = new RecordingTransportBenchmarkClient();
        var security = new TransportSecurity(policy, mode, "private-benchmark-certificate-directory");
        try
        {
            Console.SetIn(commands);
            Console.SetOut(captured);
            await TransportMeasurement.RunAsync(client, "opc.tcp://localhost/measurement", workload, 1, operations, CancellationToken.None, security);
        }
        finally
        {
            Console.SetIn(input);
            Console.SetOut(output);
        }
        Assert.That(client.Connections, Is.EqualTo(1));
        Assert.That(client.Iterations, Is.EqualTo(Enumerable.Range(0, TransportContract.WarmupOperations + operations)));
        var lines = captured.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.That(lines, Has.Length.EqualTo(3));
        var messages = lines.Select(static line => JsonSerializer.Deserialize(line["TransportMeasurement: ".Length..],
            TransportJsonContext.Default.TransportMessage)!).ToArray();
        Assert.That(messages.Select(static message => message.Kind), Is.EqualTo(new[] { "client-ready", "client-measured", "client-result" }));
        Assert.That(messages[0].Security!.Policy, Is.EqualTo(policy));
        Assert.That(messages[0].Security!.Mode, Is.EqualTo(mode));
        Assert.That(messages[0].Security!.Identity, Is.EqualTo("Anonymous"));
        Assert.That(messages[0].Security!.PolicyUri, Is.EqualTo(security.PolicyUri));
        Assert.That(captured.ToString(), Does.Not.Contain(security.PkiDirectory));
        var result = messages[^1].Result!;
        Assert.That(result.Workload, Is.EqualTo(workload));
        Assert.That(result.RequestedOperations, Is.EqualTo(operations));
        Assert.That(result.AttemptedOperations, Is.EqualTo(operations));
        Assert.That(result.SuccessfulOperations, Is.EqualTo(operations));
        Assert.That(result.LatencyTicks, Has.Length.EqualTo(operations));
        Assert.That(result.Failure, Is.Null);
    }

    /// <summary>
    /// 首项或中途失败均保存准确尝试数和成功数；短调用允许零时钟差，未执行槽位保持零。
    /// </summary>
    [TestCase(0)]
    [TestCase(3)]
    public async Task RejectedOperationStopsMeasurementAndRetainsFailure(int successful)
    {
        const int operations = 1000;
        var input = Console.In;
        var output = Console.Out;
        using var commands = new StringReader("go\nreport\nclose\n");
        using var captured = new StringWriter(CultureInfo.InvariantCulture);
        await using var client = new RecordingTransportBenchmarkClient
        {
            FailureIteration = TransportContract.WarmupOperations + successful
        };
        try
        {
            Console.SetIn(commands);
            Console.SetOut(captured);
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await TransportMeasurement.RunAsync(client, "opc.tcp://localhost/measurement", "ReadMixed", 1, operations, CancellationToken.None));
        }
        finally
        {
            Console.SetIn(input);
            Console.SetOut(output);
        }
        Assert.That(client.Iterations, Is.EqualTo(Enumerable.Range(0, TransportContract.WarmupOperations + successful + 1)));
        var lines = captured.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.That(lines, Has.Length.EqualTo(3));
        var message = JsonSerializer.Deserialize(lines[^1]["TransportMeasurement: ".Length..], TransportJsonContext.Default.TransportMessage)!;
        Assert.That(message.Kind, Is.EqualTo("client-result"));
        var result = message.Result!;
        Assert.That(result.RequestedOperations, Is.EqualTo(operations));
        Assert.That(result.AttemptedOperations, Is.EqualTo(successful + 1));
        Assert.That(result.SuccessfulOperations, Is.EqualTo(successful));
        Assert.That(result.Failure, Does.Contain("The measured operation was rejected."));
        Assert.That(result.LatencyTicks, Has.Length.EqualTo(operations));
        Assert.That(result.LatencyTicks.Take(successful + 1), Is.All.GreaterThanOrEqualTo(0));
        Assert.That(result.LatencyTicks.Take(successful + 1).Sum(), Is.LessThanOrEqualTo(result.ElapsedTicks));
        Assert.That(result.LatencyTicks.Skip(successful + 1), Is.All.EqualTo(0));
    }
}
