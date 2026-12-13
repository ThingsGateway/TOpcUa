using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>
/// 实际文件提交、重开、校验与崩溃尾部恢复，不使用模拟文件系统代替落盘行为。
/// </summary>
public sealed class HistoryFileStoreTests
{
    /// <summary>
    /// 文件头绑定标准和业务命名空间，避免数字索引重用造成历史身份漂移。
    /// </summary>
    private static readonly string[] Namespaces = { UaBinarySchema.UaNamespaceUri, "urn:test:history" };

    /// <summary>
    /// 每个用例在任务隔离根中创建自己的文件夹，不写源码或系统临时根。
    /// </summary>
    private string _directory = null!;

    /// <summary>
    /// 真实存储路径只属于当前用例，所有句柄关闭后才能删除。
    /// </summary>
    private string _path = null!;

    /// <summary>
    /// 从仓库执行包装器的明确产物路径解析任务根，缺少隔离配置时停止而不污染工作区。
    /// </summary>
    [SetUp]
    public void CreateDirectory()
    {
        var artifacts = Environment.GetEnvironmentVariable("OPCUA_ARTIFACTS")
            ?? throw new InvalidOperationException("Run history file tests with eng/run_dotnet.py.");
        var root = Path.GetDirectoryName(Path.GetFullPath(artifacts))!;
        _directory = Path.Combine(root, "history-store-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        _path = Path.Combine(_directory, "history.bin");
    }

    /// <summary>
    /// 只删除本用例创建的精确目录，不清理其它任务文件或正在使用的运行包。
    /// </summary>
    [TearDown]
    public void DeleteDirectory()
    {
        if (_directory != null && Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }

    /// <summary>
    /// 多次打开后值、删除和修改信息均保留，恢复过程不会重复追加旧操作。
    /// </summary>
    [Test]
    public async Task ReopeningRestoresCommittedValuesDeletedVersionsAndAuthors()
    {
        using (var store = new UaFileHistoryStore(_path, Namespaces))
        {
            await HistoryStoreTests.Update(store, PerformUpdateType.Insert, HistoryStoreTests.Value(1, 10), HistoryStoreTests.Value(2, 20));
            await HistoryStoreTests.Update(store, PerformUpdateType.Replace, HistoryStoreTests.Value(1, 11));
            await store.UpdateAsync(new DeleteAtTimeDetails
            {
                NodeId = HistoryStoreTests.NodeId,
                ReqTimes = new[] { HistoryStoreTests.Origin.AddSeconds(2) }
            }, HistoryStoreTests.Context);
        }
        var length = new FileInfo(_path).Length;
        using (var restored = new UaFileHistoryStore(_path, Namespaces))
        {
            Assert.That(new FileInfo(_path).Length, Is.EqualTo(length));
            using var raw = await restored.OpenReaderAsync(HistoryStoreTests.NodeId, HistoryStoreTests.Range(0, 3));
            Assert.That((await raw.ReadAsync(10)).DataValues.Single().Value!.Value.GetInt32(), Is.EqualTo(11));
            using var modified = await restored.OpenReaderAsync(HistoryStoreTests.NodeId, HistoryStoreTests.Range(0, 3, modified: true));
            var page = await modified.ReadAsync(10);
            Assert.That(page.DataValues.Select(item => item.Value!.Value.GetInt32()), Is.EqualTo(new[] { 10, 20 }));
            Assert.That(page.ModificationInfos!.Select(item => item.UpdateType), Is.EqualTo(new[] { HistoryUpdateType.Replace, HistoryUpdateType.Delete }));
            Assert.That(page.ModificationInfos!.Select(item => item.UserName), Is.All.EqualTo(HistoryStoreTests.Context.UserName));
            await HistoryStoreTests.Update(restored, PerformUpdateType.Insert, HistoryStoreTests.Value(3, 30));
        }
        using var reopened = new UaFileHistoryStore(_path, Namespaces);
        using var reader = await reopened.OpenReaderAsync(HistoryStoreTests.NodeId, HistoryStoreTests.Range(0, 4));
        Assert.That((await reader.ReadAsync(10)).DataValues.Select(item => item.Value!.Value.GetInt32()), Is.EqualTo(new[] { 11, 30 }));
    }

    /// <summary>
    /// 归档只保存原始值，重开后的插值和时间平均必须采用宿主本次提供的合同；配置不能被错误追加为数据日志。
    /// </summary>
    [TestCase(true, TestName = "HistoryFileReopen_WithSteppedConfiguration")]
    [TestCase(false, TestName = "HistoryFileReopen_WithDefaultConfiguration")]
    public async Task ReopeningUsesTheCurrentHostConfigurationWithoutChangingArchivedValues(bool provideConfiguration)
    {
        var configuration = new UaHistoricalDataConfiguration { ConfigurationId = new UaNodeId("Stepped.Configuration", 1), Stepped = true };
        var options = new UaHistoryOptions
        {
            DataConfigurations = new Dictionary<UaNodeId, UaHistoricalDataConfiguration>
            { [HistoryStoreTests.NodeId] = configuration }
        };
        using (var store = new UaFileHistoryStore(_path, Namespaces, options))
        {
            var inserted = await HistoryStoreTests.Update(store, PerformUpdateType.Insert, HistoryStoreTests.Value(0, 0), HistoryStoreTests.Value(10, 100));
            Assert.That(inserted.OperationResults, Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.Good }));
            using var initial = await store.OpenReaderAsync(HistoryStoreTests.NodeId, new ReadAtTimeDetails
            { UseSimpleBounds = true, ReqTimes = new[] { HistoryStoreTests.Origin.AddSeconds(5) } });
            Assert.That((await initial.ReadAsync(1)).DataValues.Single().Value!.Value.GetInt32(), Is.Zero);
        }
        var journal = File.ReadAllBytes(_path);
        using var reopened = new UaFileHistoryStore(_path, Namespaces, provideConfiguration ? options : null);
        Assert.That(reopened.GetDataConfiguration(HistoryStoreTests.NodeId).Stepped, Is.EqualTo(provideConfiguration));
        using var raw = await reopened.OpenReaderAsync(HistoryStoreTests.NodeId, HistoryStoreTests.Range(0, 11));
        var originals = (await raw.ReadAsync(10)).DataValues;
        Assert.That(originals.Select(value => value.Value!.Value.GetInt32()), Is.EqualTo(new[] { 0, 100 }));
        Assert.That(originals.Select(value => value.SourceTimestamp), Is.EqualTo(new[] { HistoryStoreTests.Origin, HistoryStoreTests.Origin.AddSeconds(10) }));
        Assert.That(originals.Select(value => value.StatusCode), Is.All.EqualTo(UaStatusCodes.Good));
        using var atTime = await reopened.OpenReaderAsync(HistoryStoreTests.NodeId, new ReadAtTimeDetails
        { UseSimpleBounds = true, ReqTimes = new[] { HistoryStoreTests.Origin.AddSeconds(5) } });
        var interpolated = (await atTime.ReadAsync(1)).DataValues.Single();
        Assert.That(interpolated.Value!.Value.GetInt32(), Is.EqualTo(provideConfiguration ? 0 : 50));
        Assert.That(interpolated.StatusCode, Is.EqualTo(UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.HistorianInterpolated));
        Assert.That(interpolated.SourceTimestamp, Is.EqualTo(HistoryStoreTests.Origin.AddSeconds(5)));
        using var processed = await reopened.OpenReaderAsync(HistoryStoreTests.NodeId, new ReadProcessedDetails
        {
            StartTime = HistoryStoreTests.Origin,
            EndTime = HistoryStoreTests.Origin.AddSeconds(10),
            ProcessingInterval = 10000,
            AggregateType = new[] { UaNodeIds.AggregateFunctionTimeAverage2 },
            AggregateConfiguration = new AggregateConfiguration { UseServerCapabilitiesDefaults = true }
        });
        var average = (await processed.ReadAsync(1)).DataValues.Single();
        Assert.That(average.Value!.Value.Type, Is.EqualTo(UaBuiltInType.Double));
        Assert.That(average.Value!.Value.GetDouble(), Is.EqualTo(provideConfiguration ? 0 : 50));
        Assert.That(average.StatusCode, Is.EqualTo(UaStatusCodeMasks.DataValueInfoType | UaStatusCodeMasks.HistorianCalculated));
        Assert.That(average.SourceTimestamp, Is.EqualTo(HistoryStoreTests.Origin));
        reopened.Dispose();
        Assert.That(File.ReadAllBytes(_path), Is.EqualTo(journal));
    }

    /// <summary>
    /// 最后一条长度、正文或校验尾部未写完时只退休该条，先前提交和后继追加均可恢复。
    /// </summary>
    [TestCase(1)]
    [TestCase(4)]
    [TestCase(37)]
    public async Task IncompleteLastRecordIsRetiredWithoutLosingEarlierCommits(int removedBytes)
    {
        long committed;
        using (var store = new UaFileHistoryStore(_path, Namespaces))
        {
            await HistoryStoreTests.Update(store, PerformUpdateType.Insert, HistoryStoreTests.Value(1, 10));
            committed = new FileInfo(_path).Length;
            await HistoryStoreTests.Update(store, PerformUpdateType.Insert, HistoryStoreTests.Value(2, 20));
        }
        using (var stream = new FileStream(_path, FileMode.Open, FileAccess.Write)) stream.SetLength(stream.Length - removedBytes);
        using (var recovered = new UaFileHistoryStore(_path, Namespaces))
        {
            Assert.That(new FileInfo(_path).Length, Is.EqualTo(committed));
            using var read = await recovered.OpenReaderAsync(HistoryStoreTests.NodeId, HistoryStoreTests.Range(0, 3));
            Assert.That((await read.ReadAsync(10)).DataValues.Single().Value!.Value.GetInt32(), Is.EqualTo(10));
            await HistoryStoreTests.Update(recovered, PerformUpdateType.Insert, HistoryStoreTests.Value(3, 30));
        }
        using var final = new UaFileHistoryStore(_path, Namespaces);
        using var reader = await final.OpenReaderAsync(HistoryStoreTests.NodeId, HistoryStoreTests.Range(0, 4));
        Assert.That((await reader.ReadAsync(10)).DataValues.Select(item => item.Value!.Value.GetInt32()), Is.EqualTo(new[] { 10, 30 }));
    }

    /// <summary>
    /// 完整记录校验失败必须拒绝打开并保留原始文件，不把损坏伪装成普通崩溃尾部。
    /// </summary>
    [Test]
    public async Task CorruptionAndNamespaceMismatchNeverRewriteTheJournal()
    {
        using (var store = new UaFileHistoryStore(_path, Namespaces))
            await HistoryStoreTests.Update(store, PerformUpdateType.Insert, HistoryStoreTests.Value(1, 10));
        var original = File.ReadAllBytes(_path);
        Assert.Throws<InvalidDataException>(() => new UaFileHistoryStore(_path, new[] { Namespaces[0], "urn:other" }));
        Assert.That(File.ReadAllBytes(_path), Is.EqualTo(original));
        original[^1] ^= 1;
        File.WriteAllBytes(_path, original);
        Assert.Throws<InvalidDataException>(() => new UaFileHistoryStore(_path, Namespaces));
        Assert.That(File.ReadAllBytes(_path), Is.EqualTo(original));
    }

    /// <summary>
    /// 文件预算失败不能提交内存值，重开后仍为空；同一文件不能被两个存储实例同时写入。
    /// </summary>
    [Test]
    public async Task JournalCapacityRejectsBeforeMemoryCommitAndWriterOwnershipIsExclusive()
    {
        using (var initial = new UaFileHistoryStore(_path, Namespaces)) { }
        var length = new FileInfo(_path).Length;
        using (var limited = new UaFileHistoryStore(_path, Namespaces, new UaHistoryOptions { MaximumJournalBytes = length + 1 }))
        {
            Assert.Throws<IOException>(() => new UaFileHistoryStore(_path, Namespaces));
            var result = await HistoryStoreTests.Update(limited, PerformUpdateType.Insert, HistoryStoreTests.Value(1, 10));
            Assert.That(result.OperationResults, Is.EqualTo(new[] { UaStatusCodes.BadResourceUnavailable }));
            using var reader = await limited.OpenReaderAsync(HistoryStoreTests.NodeId, HistoryStoreTests.Range(0, 3));
            Assert.That((await reader.ReadAsync(10)).DataValues, Is.Empty);
            Assert.That(new FileInfo(_path).Length, Is.EqualTo(length));
        }
        using var restored = new UaFileHistoryStore(_path, Namespaces);
        using var final = await restored.OpenReaderAsync(HistoryStoreTests.NodeId, HistoryStoreTests.Range(0, 3));
        Assert.That((await final.ReadAsync(10)).DataValues, Is.Empty);
    }

    /// <summary>
    /// 大正文扩容后继续提交小正文，实际文件仍逐字节符合独立生成的扩展封装和 SHA256，输入及读者都不能污染归档。
    /// </summary>
    [TestCase(2048)]
    [TestCase(131072)]
    public async Task JournalEnvelopeMatchesGeneratedEncodingAfterBufferGrowth(int payloadLength)
    {
        var payload = new byte[payloadLength];
        for (var index = 0; index < payload.Length; index++) payload[index] = (byte)(index % 251);
        var values = new[]
        {
            new UaDataValue(new UaVariant(UaBuiltInType.ByteString, payload), SourceTimestamp: HistoryStoreTests.Origin.AddSeconds(1)),
            HistoryStoreTests.Value(2, 27),
            new UaDataValue(new UaVariant(UaBuiltInType.ByteString, Array.Empty<byte>()), SourceTimestamp: HistoryStoreTests.Origin.AddSeconds(3))
        };
        var expected = values.Select(EncodeExpectedJournalBody).ToArray();
        using (var store = new UaFileHistoryStore(_path, Namespaces))
        {
            var result = await HistoryStoreTests.Update(store, PerformUpdateType.Insert, values);
            Assert.That(result.OperationResults, Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.Good, UaStatusCodes.Good }));
            Array.Fill(payload, byte.MaxValue);
        }
        var journal = File.ReadAllBytes(_path);
        Assert.That(journal.AsSpan(0, "TOUAHST1"u8.Length).SequenceEqual("TOUAHST1"u8), Is.True);
        var position = "TOUAHST1"u8.Length;
        ReadJournalBody(journal, ref position);
        foreach (var body in expected) Assert.That(ReadJournalBody(journal, ref position), Is.EqualTo(body));
        Assert.That(position, Is.EqualTo(journal.Length));
        using var reopened = new UaFileHistoryStore(_path, Namespaces);
        using var reader = await reopened.OpenReaderAsync(HistoryStoreTests.NodeId, HistoryStoreTests.Range(0, 4));
        var restored = (await reader.ReadAsync(10)).DataValues;
        Assert.That(restored.Select(value => value.SourceTimestamp), Is.EqualTo(values.Select(value => value.SourceTimestamp)));
        var archived = (byte[])restored[0].Value!.Value.Value!;
        Assert.That(archived.Length, Is.EqualTo(payloadLength));
        Assert.That(archived.Select((value, index) => value == (byte)(index % 251)), Is.All.True);
        Assert.That(restored[1].Value!.Value.GetInt32(), Is.EqualTo(27));
        Assert.That((byte[])restored[2].Value!.Value.Value!, Is.Empty);
        Assert.That(ReadOpenJournal(), Is.EqualTo(journal));
    }

    /// <summary>
    /// 单字段满足字节串限制但整个扩展正文超限时必须在磁盘和内存提交前拒绝，后继合法提交仍能重开。
    /// </summary>
    [Test]
    public async Task OversizedHistoryEnvelopeCannotCommitAndNextWriteStillWorks()
    {
        using (var store = new UaFileHistoryStore(_path, Namespaces))
        {
            var header = ReadOpenJournal();
            var oversized = new UaDataValue(new UaVariant(UaBuiltInType.ByteString,
                new byte[UaEncodingLimits.Default.MaxByteStringLength]), SourceTimestamp: HistoryStoreTests.Origin.AddSeconds(1));
            var rejected = await HistoryStoreTests.Update(store, PerformUpdateType.Insert, oversized);
            Assert.That(rejected.OperationResults, Is.EqualTo(new[] { UaStatusCodes.BadEncodingLimitsExceeded }));
            Assert.That(ReadOpenJournal(), Is.EqualTo(header));
            using var empty = await store.OpenReaderAsync(HistoryStoreTests.NodeId, HistoryStoreTests.Range(0, 3));
            Assert.That((await empty.ReadAsync(10)).DataValues, Is.Empty);
            var accepted = await HistoryStoreTests.Update(store, PerformUpdateType.Insert, HistoryStoreTests.Value(2, 29));
            Assert.That(accepted.OperationResults, Is.EqualTo(new[] { UaStatusCodes.Good }));
        }
        using var reopened = new UaFileHistoryStore(_path, Namespaces);
        using var reader = await reopened.OpenReaderAsync(HistoryStoreTests.NodeId, HistoryStoreTests.Range(0, 3));
        var restored = (await reader.ReadAsync(10)).DataValues;
        Assert.That(restored.Length, Is.EqualTo(1));
        Assert.That(restored[0].Value!.Value.GetInt32(), Is.EqualTo(29));
        Assert.That(restored[0].SourceTimestamp, Is.EqualTo(HistoryStoreTests.Origin.AddSeconds(2)));
    }

    /// <summary>
    /// 预期正文使用独立的完整 ExtensionObject 路径，避免和日志的原位长度回填共用待测封装。
    /// </summary>
    private static byte[] EncodeExpectedJournalBody(UaDataValue value)
    {
        var output = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(output);
        writer.WriteDateTime(HistoryStoreTests.Context.ModificationTime);
        writer.WriteString(HistoryStoreTests.Context.UserName);
        writer.WriteExtensionObject(UaMessageEncoding.EncodeExtension(new UpdateDataDetails
        {
            NodeId = HistoryStoreTests.NodeId,
            PerformInsertReplace = PerformUpdateType.Insert,
            UpdateValues = new[] { value }
        }));
        return output.WrittenSpan.ToArray();
    }

    /// <summary>
    /// 按文件格式独立读取长度与 SHA256，确认正文没有混入池容量、旧尾部或后继记录。
    /// </summary>
    private static byte[] ReadJournalBody(byte[] journal, ref int position)
    {
        Assert.That(journal.Length - position, Is.GreaterThanOrEqualTo(sizeof(int) + SHA256.HashSizeInBytes));
        var length = BinaryPrimitives.ReadInt32LittleEndian(journal.AsSpan(position));
        position += sizeof(int);
        Assert.That(length, Is.GreaterThan(0).And.LessThanOrEqualTo(journal.Length - position - SHA256.HashSizeInBytes));
        var body = journal.AsSpan(position, length).ToArray();
        position += length;
        Assert.That(journal.AsSpan(position, SHA256.HashSizeInBytes).SequenceEqual(SHA256.HashData(body)), Is.True);
        position += SHA256.HashSizeInBytes;
        return body;
    }

    /// <summary>
    /// 只读快照允许当前存储继续独占写入，避免 Windows 的共享模式把文件锁错误误报为协议失败。
    /// </summary>
    private byte[] ReadOpenJournal()
    {
        using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var snapshot = new byte[checked((int)stream.Length)];
        stream.ReadExactly(snapshot);
        return snapshot;
    }
}
