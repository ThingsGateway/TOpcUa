using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace TGateway.OpcUa.QuickStart;

/// <summary>演示供应商默认配置为独立运行模式文件，成功原子替换才报告恢复完成，不修改用户或系统证书。</summary>
internal sealed class SampleConfigurationResetProvider : IUaServerConfigurationResetProvider
{
    /// <summary>文件属于调用方明确选择的示例目录，不从工作目录推断部署配置。</summary>
    private readonly string _path;
    /// <summary>只记录实际进入恢复者的次数，用于示例核对真实副作用。</summary>
    private int _calls;
    /// <summary>示例确认网络调用只恢复一次。</summary>
    internal int Calls => Volatile.Read(ref _calls);
    /// <summary>显式提供供应商配置文件，不读取凭据、私钥或网关配置。</summary>
    internal SampleConfigurationResetProvider(string path) => _path = path;

    /// <summary>先写独占临时文件，最后复核取消再原子替换；失败保留原模式并清理临时材料。</summary>
    public async ValueTask ResetToServerDefaultsAsync(CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _calls);
        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temporary, "vendor-default", Encoding.UTF8, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested(); File.Move(temporary, _path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
