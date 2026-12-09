using System;

namespace TGateway.OpcUa.Tests;

/// <summary>仅弱持有真实认证取得的凭据图，防止生命周期断言自身延长被测对象的寿命。</summary>
internal sealed record UserCredentialReferences(
    WeakReference<UaManagedUser> User,
    WeakReference<UaStoredUser> Credential,
    WeakReference<byte[]> Salt,
    WeakReference<byte[]> Hash,
    WeakReference<string> Description);
