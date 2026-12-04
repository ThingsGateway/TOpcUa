using System;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Threading;

namespace TGateway.OpcUa;

/// <summary>不可变原生TLS完整链由配置和连接共同持有，建链只在低频准备阶段执行。</summary>
internal sealed class UaTlsCertificateContext
{
    /// <summary>准备阶段离线建链并保留本代叶及签发者句柄，原生选证回调借用其中的目标证书。</summary>
    internal SslStreamCertificateContext Context { get; }
    /// <summary>持有配置或连接的数量，最后一个引用退出后归还叶和中间证书。</summary>
    private int _references = 1;

    /// <summary>成功后接管独占叶和私钥，附加签发者由框架复制而不接管调用方句柄。</summary>
    internal UaTlsCertificateContext(X509Certificate2 certificate, ReadOnlySpan<X509Certificate2> issuers)
    {
        var additional = new X509Certificate2Collection();
        foreach (var issuer in issuers) additional.Add(issuer);
        Context = SslStreamCertificateContext.Create(certificate, additional, offline: true);
    }

    /// <summary>复制只增加当前不可变上下文引用，不重复解析完整链、导出私钥或分配原生证书副本。</summary>
    internal void Retain() => Interlocked.Increment(ref _references);

    /// <summary>全部配置及连接所有权结束后释放公开句柄，平台上下文的安全句柄随后正常回收。</summary>
    internal void Release()
    {
        if (Interlocked.Decrement(ref _references) != 0) return;
        foreach (var issuer in Context.IntermediateCertificates) issuer.Dispose();
        Context.TargetCertificate.Dispose();
    }
}
