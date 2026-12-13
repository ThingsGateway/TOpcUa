using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;

using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>
/// 先持久日志后发布内存状态的独立文件历史存储，重开时校验并重放标准生成的历史详情。
/// </summary>
public sealed class UaFileHistoryStore : UaMemoryHistoryStore
{
    /// <summary>
    /// 本地存储格式的固定版本魔数，与 OPC UA 协议消息或标准类型编号无关。
    /// </summary>
    private static ReadOnlySpan<byte> Magic => "TOUAHST1"u8;

    /// <summary>
    /// 每条记录由 Int32 长度、正文和 SHA256 组成，长度先校验再分配。
    /// </summary>
    private const int LengthBytes = sizeof(int), HashBytes = SHA256.HashSizeInBytes;

    /// <summary>DataValue 的值存在位及 Variant 的内置类型位，供已编码归档选择非递归路径。</summary>
    private const byte ValuePresentMask = 1, VariantTypeMask = 0x3f;

    /// <summary>
    /// 当前实例独占写句柄，FileShare.Read 允许只读诊断但禁止第二个写入者。
    /// </summary>
    private readonly FileStream _journal;

    /// <summary>
    /// 文件总预算包含头、校验和和已提交删除记录，不以当前内存容量冒充日志容量。
    /// </summary>
    private readonly long _maximumJournalBytes;

    /// <summary>
    /// 文件头固定的命名空间数量，顶层历史节点不能引用未登记的索引。
    /// </summary>
    private readonly int _namespaceCount;

    /// <summary>
    /// 构造阶段只恢复内存，不重复追加已经存在的提交。
    /// </summary>
    private bool _replaying = true;

    /// <summary>
    /// 写入失败且尾部回滚也失败后停止接纳修改，避免在未知日志边界继续追加。
    /// </summary>
    private bool _faulted;

    /// <summary>
    /// 固定文件和命名空间顺序；不同顺序不能重用已有数字 NodeId 档案。
    /// </summary>
    public UaFileHistoryStore(string path, IReadOnlyList<string> namespaceUris, UaHistoryOptions? options = null) : base(options)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(namespaceUris);
        if (namespaceUris.Count is < 1 or > ushort.MaxValue || namespaceUris[0] != UaBinarySchema.UaNamespaceUri)
            throw new ArgumentException("The history namespace table must begin with the OPC UA standard namespace.", nameof(namespaceUris));
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(directory);
        _maximumJournalBytes = (options ?? new UaHistoryOptions()).MaximumJournalBytes;
        _namespaceCount = namespaceUris.Count;
        _journal = new FileStream(Path.GetFullPath(path), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        try
        {
            var header = EncodeNamespaces(namespaceUris);
            if (_journal.Length == 0)
            {
                if (Magic.Length + LengthBytes + header.Length + HashBytes > _maximumJournalBytes)
                    throw new UaException(UaStatusCodes.BadResourceUnavailable, "The history journal budget cannot contain its namespace header.");
                _journal.Write(Magic);
                Append(header);
            }
            else Restore(header);
            _replaying = false;
        }
        catch
        {
            _journal.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 命名空间顺序和完整 URI 编入文件头，不依赖开发机的运行时类型或程序集名称。
    /// </summary>
    private static byte[] EncodeNamespaces(IReadOnlyList<string> namespaces)
    {
        using var output = UaMessageEncoding.CreateBuffer();
        var writer = new UaBinaryWriter(output);
        writer.WriteInt32(namespaces.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var uri in namespaces)
        {
            if (string.IsNullOrWhiteSpace(uri) || !seen.Add(uri))
                throw new ArgumentException("History namespace URIs must be non-empty and unique.", nameof(namespaces));
            writer.WriteString(uri);
        }
        return output.Span.ToArray();
    }

    /// <summary>
    /// 非递归归档值直接复用独占正文，递归类型仍经完整解码与编码验证外层增加的深度。
    /// </summary>
    protected override void PersistValue(UaNodeId nodeId, PerformUpdateType mode, ReadOnlySpan<byte> body, UaHistoryUpdateContext context)
    {
        if (_replaying) return;
        if ((body[0] & ValuePresentMask) == 0 || (UaBuiltInType)(body[1] & VariantTypeMask) < UaBuiltInType.DataValue)
        {
            ValidateNamespace(nodeId);
            using var output = UaMessageEncoding.CreateBuffer();
            var writer = new UaBinaryWriter(output);
            var position = WriteHeader(ref writer, UaBinaryEncodingIds.UpdateDataDetails, context);
            UaProtocolCodec.WriteUpdateDataDetailsEncodedDataValue(ref writer, nodeId, mode, body);
            Commit(output.TotalMemory.Span[..writer.WrittenCount], position);
            return;
        }
        var reader = new UaBinaryReader(body);
        var value = reader.ReadDataValue();
        reader.EnsureEnd();
        Persist(new UpdateDataDetails { NodeId = nodeId, PerformInsertReplace = mode, UpdateValues = new[] { value } }, context);
    }

    /// <summary>
    /// 源生成详情直接写入日志缓冲并回填扩展正文长度；完整校验及 Flush 成功后基类才发布内存变更。
    /// </summary>
    protected override void Persist(HistoryUpdateDetails details, UaHistoryUpdateContext context)
    {
        ValidateNamespace(details);
        if (_replaying) return;
        using var output = UaMessageEncoding.CreateBuffer();
        var writer = new UaBinaryWriter(output);
        var position = WriteHeader(ref writer, details.BinaryEncodingId, context);
        details.Encode(ref writer);
        Commit(output.TotalMemory.Span[..writer.WrittenCount], position);
    }

    /// <summary>普通详情与已编码值共用故障状态和日志外壳，在正文后回填同一个长度位置。</summary>
    private int WriteHeader(ref UaBinaryWriter writer, uint encodingId, UaHistoryUpdateContext context)
    {
        if (_faulted)
            throw new UaException(UaStatusCodes.BadResourceUnavailable, "The history journal is in a failed state.");
        writer.WriteDateTime(context.ModificationTime);
        writer.WriteString(context.UserName);
        writer.WriteNodeId(new UaNodeId(encodingId));
        writer.WriteByte((byte)UaExtensionObjectEncodings.Binary);
        var lengthPosition = writer.WrittenCount;
        writer.WriteInt32(0);
        return lengthPosition;
    }

    /// <summary>同一正文限额和提交边界用于两种来源，追加成功前不发布内存记录。</summary>
    private void Commit(Span<byte> record, int lengthPosition)
    {
        var bodyLength = record.Length - lengthPosition - LengthBytes;
        if (bodyLength > UaEncodingLimits.Default.MaxByteStringLength)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The history update body exceeds the encoding limit.");
        BinaryPrimitives.WriteInt32LittleEndian(record.Slice(lengthPosition, LengthBytes), bodyLength);
        try
        {
            Append(record);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new UaException(UaStatusCodes.BadResourceUnavailable, "The history journal could not commit the operation.", exception);
        }
    }

    /// <summary>
    /// 记录先做总容量检查，失败只截回本次写入前的准确边界，不修改任何其它文件。
    /// </summary>
    private void Append(ReadOnlySpan<byte> body)
    {
        var start = _journal.Length;
        if (body.Length > _maximumJournalBytes - start - LengthBytes - HashBytes)
            throw new UaException(UaStatusCodes.BadResourceUnavailable, "The history journal capacity is exhausted.");
        Span<byte> length = stackalloc byte[LengthBytes];
        BinaryPrimitives.WriteInt32LittleEndian(length, body.Length);
        Span<byte> hash = stackalloc byte[HashBytes];
        SHA256.HashData(body, hash);
        try
        {
            _journal.Position = start;
            _journal.Write(length);
            _journal.Write(body);
            _journal.Write(hash);
            _journal.Flush(true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            try { _journal.SetLength(start); _journal.Flush(true); }
            catch (Exception rollback) when (rollback is IOException or UnauthorizedAccessException) { _faulted = true; }
            throw;
        }
    }

    /// <summary>
    /// 校验头和每条完整记录，只将真正未写完的最后一条截回；校验失败的完整正文不被静默修复。
    /// </summary>
    private void Restore(ReadOnlySpan<byte> expectedNamespaces)
    {
        if (_journal.Length > _maximumJournalBytes)
            throw new InvalidDataException("The history journal exceeds the configured file budget.");
        Span<byte> magic = stackalloc byte[Magic.Length];
        if (_journal.Read(magic) != magic.Length || !magic.SequenceEqual(Magic))
            throw new InvalidDataException("The history journal format is invalid or unsupported.");
        var header = ReadRecord(false);
        if (!header.AsSpan().SequenceEqual(expectedNamespaces))
            throw new InvalidDataException("The history journal namespace table does not match the configured table.");
        while (_journal.Position < _journal.Length)
        {
            var body = ReadRecord(true);
            if (body == null) break;
            var reader = new UaBinaryReader(body);
            var context = new UaHistoryUpdateContext(null, reader.ReadDateTime());
            context = context with { UserName = reader.ReadString() };
            var details = UaMessageEncoding.DecodeExtension(reader.ReadExtensionObject()) as HistoryUpdateDetails
                ?? throw new InvalidDataException("The history journal contains invalid update details.");
            reader.EnsureEnd();
            ValidateNamespace(details);
            var result = UpdateAsync(details, context).GetAwaiter().GetResult();
            if ((result.StatusCode & UaStatusCodeMasks.BadSeverity) != 0)
                throw new InvalidDataException("The history journal operation cannot be restored under the configured limits.");
            if (result.OperationResults != null)
                foreach (var status in result.OperationResults)
                    if ((status & UaStatusCodeMasks.BadSeverity) != 0)
                        throw new InvalidDataException("The history journal value cannot be restored under the configured limits.");
        }
    }

    /// <summary>
    /// 追加与重放使用同一身份检查，错误在日志写入或内存提交前暴露。
    /// </summary>
    private void ValidateNamespace(HistoryUpdateDetails details)
    {
        var id = details switch
        {
            UpdateDataDetails value => value.NodeId,
            UpdateStructureDataDetails value => value.NodeId,
            UpdateEventDetails value => value.NodeId,
            DeleteEventDetails value => value.NodeId,
            DeleteAtTimeDetails value => value.NodeId,
            DeleteRawModifiedDetails value => value.NodeId,
            _ => throw new UaException(UaStatusCodes.BadHistoryOperationUnsupported, "The journal update type is not supported.")
        };
        ValidateNamespace(id);
    }

    /// <summary>顶层节点必须属于日志头固定的命名空间表，原始值和完整详情沿用相同检查。</summary>
    private void ValidateNamespace(UaNodeId id)
    {
        if (id.NamespaceIndex >= _namespaceCount)
            throw new UaException(UaStatusCodes.BadNodeIdInvalid, "The history node namespace is not present in the journal header.");
    }

    /// <summary>
    /// 单条记录先检查磁盘剩余长度和最大消息预算，再分配正文并校验完整 SHA256。
    /// </summary>
    private byte[]? ReadRecord(bool allowIncompleteTail)
    {
        var start = _journal.Position;
        Span<byte> lengthBytes = stackalloc byte[LengthBytes];
        if (_journal.Length - start < LengthBytes)
            return TruncateTail(start, allowIncompleteTail);
        _journal.ReadExactly(lengthBytes);
        var length = BinaryPrimitives.ReadInt32LittleEndian(lengthBytes);
        if (length <= 0 || length > UaEncodingLimits.Default.MaxMessageLength)
            throw new InvalidDataException("The history journal record length is invalid.");
        if (_journal.Length - _journal.Position < (long)length + HashBytes)
            return TruncateTail(start, allowIncompleteTail);
        var body = new byte[length];
        _journal.ReadExactly(body);
        Span<byte> actual = stackalloc byte[HashBytes];
        Span<byte> expected = stackalloc byte[HashBytes];
        _journal.ReadExactly(expected);
        SHA256.HashData(body, actual);
        if (!CryptographicOperations.FixedTimeEquals(actual, expected))
            throw new InvalidDataException("The history journal checksum is invalid.");
        return body;
    }

    /// <summary>
    /// 只修复最后一条不完整记录，头部不完整时拒绝打开而不覆盖原有证据。
    /// </summary>
    private byte[]? TruncateTail(long position, bool allowed)
    {
        if (!allowed) throw new InvalidDataException("The history journal header is incomplete.");
        _journal.SetLength(position);
        _journal.Position = position;
        _journal.Flush(true);
        return null;
    }

    /// <summary>
    /// 提交锁内释放当前文件写句柄，宿主随后可由新实例打开并恢复。
    /// </summary>
    protected override void DisposeCore() => _journal.Dispose();
}
