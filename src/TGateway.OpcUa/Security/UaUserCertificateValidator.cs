using System.Security.Cryptography.X509Certificates;

namespace TGateway.OpcUa;

/// <summary>
/// 用户证明、用途与显式信任均通过后执行的授权回调；证书仅在同步调用期间有效，不得释放或保留。
/// </summary>
public delegate bool UaUserCertificateValidator(X509Certificate2 certificate);
