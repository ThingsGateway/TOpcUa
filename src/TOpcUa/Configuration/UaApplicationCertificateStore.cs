using System;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading;

namespace TOpcUa;

/// <summary>同目录原子替换和独占租约保证在线证书文件由一个实例拥有，失败不覆盖原文件。</summary>
internal sealed class UaApplicationCertificateStore : IDisposable
{
    /// <summary>当前实例已经验证的完整配置路径，不在每次写入重新解析相对目录。</summary>
    private readonly string _path;
    /// <summary>文件模式的最大编码尺寸，读取前和保存前均受同一预算限制。</summary>
    private readonly int _maximumBytes;
    /// <summary>本地PFX密码只用于导出和加载，不写入JSON合同。</summary>
    private readonly string? _password;
    /// <summary>租约与管理器同寿命；文件失败不会退回无独占保护的写入模式。</summary>
    private readonly FileStream _lease;

    /// <summary>只有显式文件配置才创建目录和租约，失败由启用入口释放尚未发布的管理器。</summary>
    internal UaApplicationCertificateStore(UaServerConfigurationOptions options)
    {
        _path = Path.GetFullPath(options.CertificateFile!); _maximumBytes = options.MaximumStoredBytes; _password = options.CertificatePassword;
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        _lease = new FileStream(_path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    /// <summary>严格读取当前文件；未知格式、空数据或超额整体拒绝，不制造默认身份。</summary>
    internal UaStoredApplicationCertificate? Read()
    {
        if (!File.Exists(_path)) return null;
        using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > _maximumBytes) throw new InvalidDataException("The application certificate file exceeds its byte limit.");
        var bytes = new byte[checked((int)stream.Length)];
        try
        {
            stream.ReadExactly(bytes);
            var value = JsonSerializer.Deserialize(bytes, UaServerConfigurationJsonContext.Default.UaStoredApplicationCertificate);
            if (value is not { Version: 1, Pfx.Length: > 0, Chain.Length: > 0 }) throw new InvalidDataException("The application certificate file is invalid or unsupported.");
            return value;
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    /// <summary>只在显式文件恢复时加载私钥，调用方负责及时释放独占证书。</summary>
    internal X509Certificate2 Load(UaStoredApplicationCertificate value) => X509CertificateLoader.LoadPkcs12(value.Pfx, _password,
        X509KeyStorageFlags.EphemeralKeySet | X509KeyStorageFlags.Exportable);

    /// <summary>TLS恢复只借用已读PFX，独占私钥句柄由配置管理器接管。</summary>
    internal X509Certificate2 LoadHttps(UaStoredApplicationCertificate value) => X509CertificateLoader.LoadPkcs12(value.HttpsPfx!, _password,
        X509KeyStorageFlags.EphemeralKeySet | X509KeyStorageFlags.Exportable);

    /// <summary>在服务器生命周期门外准备并刷新独占临时文件，成功后由调用方负责提交或删除。</summary>
    internal string Prepare(UaApplicationIdentity identity, byte[] trustList, byte[]? userTokenTrustList,
        UaTlsCertificateIdentity? https, byte[]? httpsTrustList, CancellationToken token)
    {
        var pfx = identity.Certificate.Export(X509ContentType.Pkcs12, _password);
        byte[]? bytes = null; byte[]? httpsPfx = null; string? temporary = null;
        try
        {
            httpsPfx = https?.Certificate.Export(X509ContentType.Pkcs12, _password);
            bytes = JsonSerializer.SerializeToUtf8Bytes(new UaStoredApplicationCertificate
            {
                Pfx = pfx,
                Chain = identity.Encoded,
                TrustList = trustList,
                UserTokenTrustList = userTokenTrustList,
                HttpsPfx = httpsPfx,
                HttpsChain = https?.Encoded,
                HttpsTrustList = httpsTrustList
            }, UaServerConfigurationJsonContext.Default.UaStoredApplicationCertificate);
            if (bytes.Length > _maximumBytes) throw new InvalidDataException("The application certificate file exceeds its byte limit.");
            temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes); stream.Flush(true);
            }
            token.ThrowIfCancellationRequested();
            var prepared = temporary; temporary = null;
            return prepared;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pfx);
            if (httpsPfx != null) CryptographicOperations.ZeroMemory(httpsPfx);
            if (bytes != null) CryptographicOperations.ZeroMemory(bytes);
            if (temporary != null) File.Delete(temporary);
        }
    }

    /// <summary>调用方完成最终授权和取消复核后，在身份发布的同一生命周期门内原子替换文件。</summary>
    internal void Commit(string temporary) => File.Move(temporary, _path, true);

    /// <summary>停止或启用失败均释放文件独占权，不删除可供后续实例恢复的配置。</summary>
    public void Dispose() => _lease.Dispose();
}
