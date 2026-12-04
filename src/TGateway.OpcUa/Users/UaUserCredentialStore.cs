using System;
using System.IO;
using System.Text.Json;
using System.Threading;

namespace TGateway.OpcUa;

/// <summary>服务器独占的整份凭据文件，准备失败保留旧文件，最终替换后不再报告取消。</summary>
internal sealed class UaUserCredentialStore : IDisposable
{
    /// <summary>顺序文件缓冲与凭据总预算分离。</summary>
    private const int BufferSize = 4096;
    /// <summary>目标和租约始终位于显式配置目录。</summary>
    private readonly string _path;
    /// <summary>读前及最终写前都核对正文预算。</summary>
    private readonly int _maximumBytes;
    /// <summary>阻止两个服务器同时覆盖同一凭据文件。</summary>
    private readonly FileStream _lease;

    /// <summary>只取得租约，不把现有损坏数据覆盖为空目录。</summary>
    internal UaUserCredentialStore(string path, int maximumBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = Path.GetFullPath(path); _maximumBytes = maximumBytes;
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        _lease = new(_path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    /// <summary>精确大小和源生成合同通过后才返回账户，只有文件不存在表示初始空目录。</summary>
    internal UaStoredUser[] Load()
    {
        FileStream opened;
        try { opened = new(_path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.SequentialScan); }
        catch (FileNotFoundException) { return Array.Empty<UaStoredUser>(); }
        using var stream = opened;
        if (stream.Length <= 0 || stream.Length > _maximumBytes) throw new InvalidDataException("The credential file exceeds its storage contract.");
        var document = JsonSerializer.Deserialize(stream, UaUserCredentialJsonContext.Default.UaUserCredentialDocument);
        if (document == null || document.Version != UaUserCredentialDocument.CurrentVersion || document.Users == null)
            throw new InvalidDataException("The credential document version or user directory is invalid.");
        return document.Users;
    }

    /// <summary>慢速准备在模型锁外完成，提交前复核原认证和取消，替换后只发布已准备内存快照。</summary>
    internal void Save(UaStoredUser[] users, Action validate, CancellationToken token)
    {
        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new UaUserCredentialWriteStream(temporary, _maximumBytes))
            {
                JsonSerializer.Serialize(stream, new UaUserCredentialDocument { Version = UaUserCredentialDocument.CurrentVersion, Users = users },
                    UaUserCredentialJsonContext.Default.UaUserCredentialDocument);
                if (stream.Length > _maximumBytes) throw new InvalidDataException("The credential directory exceeds its storage budget.");
                stream.Flush(flushToDisk: true);
            }
            validate(); token.ThrowIfCancellationRequested();
            File.Move(temporary, _path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    /// <summary>管理器已排空同步变更后释放唯一写租约。</summary>
    public void Dispose() => _lease.Dispose();
}
