using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>验证归档正文复用保持标准日志字节、递归限制、输入隔离和逐值提交结果。</summary>
public sealed class HistoryEncodedValueTests
{
    /// <summary>日志固定命名空间与既有历史用例的业务节点一致。</summary>
    private static readonly string[] Namespaces = { UaBinarySchema.UaNamespaceUri, "urn:test:history" };

    /// <summary>本用例拥有的临时目录，不与其他实例共享日志。</summary>
    private string _directory = null!;

    /// <summary>在验证进程指定的临时根中建立唯一目录。</summary>
    [SetUp]
    public void CreateDirectory()
    {
        var artifacts = Environment.GetEnvironmentVariable("OPCUA_ARTIFACTS")
            ?? throw new InvalidOperationException("Run history tests with the isolated wrapper.");
        _directory = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(artifacts))!, "history-encoded", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
    }

    /// <summary>存储句柄退出后仅删除本用例创建的目录。</summary>
    [TearDown]
    public void DeleteDirectory() => Directory.Delete(_directory, true);

    /// <summary>缺失值、文本、矩阵和扩展正文经真实提交后与完整标准编码字节一致。</summary>
    [TestCase("Absent")]
    [TestCase("Null")]
    [TestCase("Text")]
    [TestCase("Bytes")]
    [TestCase("Matrix")]
    [TestCase("LocalizedText")]
    [TestCase("QualifiedName")]
    [TestCase("Extension")]
    [TestCase("NaN")]
    [TestCase("NegativeZero")]
    public async Task JournalBytesAndRestoredValuesMatchFullEncoding(string shape)
    {
        var bytes = new byte[] { 0, 3, 251, 255 };
        UaVariant? variant = shape switch
        {
            "Absent" => null,
            "Null" => default(UaVariant),
            "Text" => new(UaBuiltInType.String, "历史\0\U0001F600"),
            "Bytes" => new(UaBuiltInType.ByteString, bytes),
            "Matrix" => new(UaBuiltInType.Double, new[] { -0d, double.NaN, double.NegativeInfinity, double.MaxValue }, true, new[] { 2, 2 }),
            "LocalizedText" => new(UaBuiltInType.LocalizedText, new[] { new UaLocalizedText("历史", "zh-CN"), default(UaLocalizedText) }, true),
            "QualifiedName" => new(UaBuiltInType.QualifiedName, new[] { new UaQualifiedName(1, "温度"), default(UaQualifiedName) }, true),
            "Extension" => new(UaBuiltInType.ExtensionObject, new UaExtensionObject(new UaNodeId(65001, 1), 1, bytes)),
            "NaN" => UaVariant.FromDouble(BitConverter.Int64BitsToDouble(0x7ff8000000000042L)),
            _ => UaVariant.FromDouble(-0d)
        };
        var value = new UaDataValue(variant, UaStatusCodes.Uncertain, HistoryStoreTests.Origin.AddSeconds(1),
            HistoryStoreTests.Origin.AddSeconds(2), 9999, 17);
        var expected = EncodeExpected(value);
        var path = Path.Combine(_directory, "journal.bin");
        using (var store = new UaFileHistoryStore(path, Namespaces))
        {
            var result = await HistoryStoreTests.Update(store, PerformUpdateType.Insert, value);
            Assert.That(result.OperationResults, Is.EqualTo(new[] { UaStatusCodes.Good }));
            Array.Fill(bytes, (byte)9);
        }
        var journal = File.ReadAllBytes(path);
        var position = "TOUAHST1"u8.Length;
        ReadRecord(journal, ref position);
        Assert.That(ReadRecord(journal, ref position), Is.EqualTo(expected));
        Assert.That(position, Is.EqualTo(journal.Length));
        using var reopened = new UaFileHistoryStore(path, Namespaces);
        using var reader = await reopened.OpenReaderAsync(HistoryStoreTests.NodeId, HistoryStoreTests.Range(0, 3));
        var page = await reader.ReadAsync(10);
        Assert.That(page.DataValues, Has.Length.EqualTo(1));
        Assert.That(page.DataValues[0].Value?.Type, Is.EqualTo(variant?.Type));
        Assert.That(EncodeExpected(page.DataValues[0]), Is.EqualTo(expected));
    }

    /// <summary>根值达到深度上限时仍必须拒绝多一层的日志封装，且不能影响本批后继合法值。</summary>
    [TestCase(UaBuiltInType.Variant)]
    [TestCase(UaBuiltInType.DataValue)]
    [TestCase(UaBuiltInType.DiagnosticInfo)]
    public async Task RecursiveRootLimitDoesNotBypassJournalDepth(UaBuiltInType type)
    {
        var maximum = UaEncodingLimits.Default.MaxDepth;
        var rejected = new UaDataValue(RecursiveValue(type, maximum), SourceTimestamp: HistoryStoreTests.Origin.AddSeconds(1));
        var accepted = new UaDataValue(RecursiveValue(type, maximum - 1), SourceTimestamp: HistoryStoreTests.Origin.AddSeconds(2));
        var root = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(root);
        writer.WriteDataValue(rejected);
        Assert.That(root.WrittenCount, Is.GreaterThan(0));
        var path = Path.Combine(_directory, "depth.bin");
        using (var store = new UaFileHistoryStore(path, Namespaces))
        {
            var result = await HistoryStoreTests.Update(store, PerformUpdateType.Insert, rejected, accepted);
            Assert.That(result.OperationResults, Is.EqualTo(new[] { UaStatusCodes.BadEncodingLimitsExceeded, UaStatusCodes.Good }));
        }
        using var reopened = new UaFileHistoryStore(path, Namespaces);
        using var reader = await reopened.OpenReaderAsync(HistoryStoreTests.NodeId, HistoryStoreTests.Range(0, 3));
        var page = await reader.ReadAsync(10);
        Assert.That(page.DataValues, Has.Length.EqualTo(1));
        Assert.That(EncodeExpected(page.DataValues[0]), Is.EqualTo(EncodeExpected(accepted)));
    }

    /// <summary>延后扩展先成为独占的不透明正文，日志封装不得重新深入已经封闭的模型。</summary>
    [Test]
    public async Task DeferredExtensionBecomesOpaqueBeforeJournalEnvelope()
    {
        var inner = new HistoryData
        {
            DataValues = new[] { new UaDataValue(
            RecursiveValue(UaBuiltInType.Variant, UaEncodingLimits.Default.MaxDepth - 2)) }
        };
        var value = new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, UaExtensionObject.FromModel(inner)),
            SourceTimestamp: HistoryStoreTests.Origin.AddSeconds(1));
        var root = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(root);
        writer.WriteDataValue(value);
        var rootReader = new UaBinaryReader(root.WrittenSpan);
        var encoded = (UaExtensionObject)rootReader.ReadDataValue().Value!.Value.Value!;
        var expected = encoded.Body!.ToArray();
        var path = Path.Combine(_directory, "extension.bin");
        using (var store = new UaFileHistoryStore(path, Namespaces))
        {
            var result = await HistoryStoreTests.Update(store, PerformUpdateType.Insert, value);
            Assert.That(result.OperationResults, Is.EqualTo(new[] { UaStatusCodes.Good }));
        }
        using var reopened = new UaFileHistoryStore(path, Namespaces);
        using var reader = await reopened.OpenReaderAsync(HistoryStoreTests.NodeId, HistoryStoreTests.Range(0, 2));
        var restored = (UaExtensionObject)(await reader.ReadAsync(1)).DataValues[0].Value!.Value.Value!;
        Assert.That(restored.Body, Is.EqualTo(expected));
        Assert.That(UaMessageEncoding.DecodeExtension(restored), Is.TypeOf<HistoryData>());
    }

    /// <summary>普通字节串只保留必要归档副本，预热后的完整文件写入不得恢复逐值解码分配。</summary>
    [Test]
    [NonParallelizable]
    public async Task ByteStringCommitsAvoidDecodedPayloadCopy()
    {
        const int count = 16, payloadBytes = 4096, overheadBudget = 1024;
        var values = Enumerable.Range(1, count).Select(static index => new UaDataValue(
            new UaVariant(UaBuiltInType.ByteString, new byte[payloadBytes]), SourceTimestamp: HistoryStoreTests.Origin.AddSeconds(index))).ToArray();
        var update = new UpdateDataDetails { NodeId = HistoryStoreTests.NodeId, PerformInsertReplace = PerformUpdateType.Insert, UpdateValues = values };
        using (var warm = new UaFileHistoryStore(Path.Combine(_directory, "warm.bin"), Namespaces))
            await warm.UpdateAsync(update, HistoryStoreTests.Context);
        using var store = new UaFileHistoryStore(Path.Combine(_directory, "measured.bin"), Namespaces);
        var measurementThread = Environment.CurrentManagedThreadId;
        var before = GC.GetAllocatedBytesForCurrentThread();
        var result = await store.UpdateAsync(update, HistoryStoreTests.Context);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(Environment.CurrentManagedThreadId, Is.EqualTo(measurementThread));
        Assert.That(result.OperationResults, Is.All.EqualTo(UaStatusCodes.Good));
        Assert.That(allocated, Is.LessThanOrEqualTo(count * (payloadBytes + overheadBudget)));
        using var reader = await store.OpenReaderAsync(HistoryStoreTests.NodeId, HistoryStoreTests.Range(0, count + 1));
        Assert.That((await reader.ReadAsync(count)).DataValues, Has.Length.EqualTo(count));
    }

    /// <summary>以完整标准扩展编码建立期望日志，不调用已编码正文入口。</summary>
    private static byte[] EncodeExpected(UaDataValue value)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        writer.WriteDateTime(HistoryStoreTests.Context.ModificationTime);
        writer.WriteString(HistoryStoreTests.Context.UserName);
        writer.WriteExtensionObject(UaMessageEncoding.EncodeExtension(new UpdateDataDetails
        {
            NodeId = HistoryStoreTests.NodeId,
            PerformInsertReplace = PerformUpdateType.Insert,
            UpdateValues = new[] { value }
        }));
        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>独立解析文件记录的长度与摘要，拒绝把缓冲容量误当已提交长度。</summary>
    private static byte[] ReadRecord(byte[] journal, ref int position)
    {
        var length = BinaryPrimitives.ReadInt32LittleEndian(journal.AsSpan(position));
        position += sizeof(int);
        var result = journal.AsSpan(position, length).ToArray();
        position += length;
        Assert.That(journal.AsSpan(position, SHA256.HashSizeInBytes).ToArray(), Is.EqualTo(SHA256.HashData(result)));
        position += SHA256.HashSizeInBytes;
        return result;
    }

    /// <summary>构造指定根深度的三种递归值，最外层历史详情应再消耗一次深度。</summary>
    private static UaVariant RecursiveValue(UaBuiltInType type, int depth)
    {
        if (type == UaBuiltInType.DiagnosticInfo)
        {
            var diagnostic = new UaDiagnosticInfo { AdditionalInfo = "leaf" };
            for (var index = 2; index < depth; index++) diagnostic = new UaDiagnosticInfo { InnerDiagnosticInfo = diagnostic };
            return new UaVariant(type, diagnostic);
        }
        var value = UaVariant.FromInt32(7);
        for (var index = 1; index < depth; index++)
            value = new UaVariant(type, type == UaBuiltInType.Variant ? (object)value : new UaDataValue(value));
        return value;
    }
}
