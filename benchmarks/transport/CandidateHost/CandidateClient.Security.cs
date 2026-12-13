using System;
using System.IO;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.TransportBenchmarks;

/// <summary>在线权限变更及未知应用证书拒绝均消费真实服务结果。</summary>
internal sealed partial class CandidateClient
{
    /// <summary>拒绝请求后继续验证合法会话；权限声明无论操作成功与否均在退出时恢复。</summary>
    private async ValueTask SecurityWorkloadAsync(int iteration, CancellationToken cancellationToken)
    {
        if (!_settings.IsProtected) throw new InvalidOperationException("Security workloads require a protected endpoint.");
        if (_workload == "SecurityTrustReject")
        {
            using var certificate = X509CertificateLoader.LoadPkcs12FromFile(Path.Combine(_settings.PkiDirectory!, "untrusted.pfx"),
                null, X509KeyStorageFlags.EphemeralKeySet | X509KeyStorageFlags.Exportable);
            await using var client = _security!.CreateClient(certificate);
            var rejected = false;
            try
            {
                await OpenBenchmarkChannelAsync(client, _client.Endpoint!.AbsoluteUri, cancellationToken);
                var response = await client.GetEndpointsAsync(new GetEndpointsRequest
                { EndpointUrl = _client.Endpoint.AbsoluteUri }, cancellationToken);
                Good(response.ResponseHeader.ServiceResult);
            }
            catch (UaException error) when (error.StatusCode is UaStatusCodes.BadCertificateUntrusted or UaStatusCodes.BadSecurityChecksFailed or UaStatusCodes.BadSecureChannelClosed or UaStatusCodes.BadConnectionClosed)
            { rejected = true; }
            if (!rejected) throw new InvalidOperationException("An untrusted application certificate was accepted.");
            await ReadValuesAsync(0, 0, cancellationToken);
            return;
        }
        var initial = VariableValue(iteration, 0);
        await WriteSecurityValueAsync(initial, UaStatusCodes.Good, cancellationToken);
        try
        {
            await SetSecurityPermissionsAsync(true, false, cancellationToken);
            await WriteSecurityValueAsync(initial + .5, UaStatusCodes.BadUserAccessDenied, cancellationToken);
            await ReadSecurityValueAsync(initial, UaStatusCodes.Good, cancellationToken);
            await SetSecurityPermissionsAsync(false, true, cancellationToken);
            await ReadSecurityValueAsync(initial, UaStatusCodes.BadUserAccessDenied, cancellationToken);
            await WriteSecurityValueAsync(initial + 1, UaStatusCodes.Good, cancellationToken);
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await SetSecurityPermissionsAsync(true, true, cleanup.Token);
        }
        await ReadSecurityValueAsync(initial + 1, UaStatusCodes.Good, cancellationToken);
    }

    /// <summary>通过标准属性写入两个真实角色的权限，管理权限保证同一会话可以恢复声明。</summary>
    private async ValueTask SetSecurityPermissionsAsync(bool read, bool write, CancellationToken cancellationToken)
    {
        var declarations = CandidateSecurity.Permissions(read, write);
        var extensions = new UaExtensionObject[declarations.Length];
        for (var index = 0; index < extensions.Length; index++) extensions[index] = UaMessageEncoding.EncodeExtension(declarations[index]);
        var response = await _client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[] { new WriteValue
        {
            NodeId = _nodes[0], AttributeId = UaAttributeIds.RolePermissions,
            Value = new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, extensions, true))
        } }
        }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        RequireStatuses(response.Results, 1);
    }

    /// <summary>成功和拒绝使用同一数值请求，拒绝状态必须由服务端返回。</summary>
    private async ValueTask WriteSecurityValueAsync(double value, uint expectedStatus, CancellationToken cancellationToken)
    {
        var response = await _client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[] { new WriteValue
        { NodeId = _nodes[0], AttributeId = UaAttributeIds.Value, Value = new UaDataValue(UaVariant.FromDouble(value)) } }
        }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        if (response.Results is not { Length: 1 } || response.Results[0] != expectedStatus)
            throw new InvalidOperationException("The value write did not enforce the active role permissions.");
    }

    /// <summary>拒绝读取不得泄露数值；成功读取完整核对类型、数值及未请求的时间戳。</summary>
    private async ValueTask ReadSecurityValueAsync(double expected, uint expectedStatus, CancellationToken cancellationToken)
    {
        var response = await _client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { new ReadValueId { NodeId = _nodes[0], AttributeId = UaAttributeIds.Value } }
        }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        if (response.Results is not { Length: 1 }) throw new InvalidOperationException("The permission read response is incomplete.");
        var result = response.Results[0];
        if (result.StatusCode != expectedStatus || result.SourceTimestamp != null || result.ServerTimestamp != null
            || (expectedStatus == UaStatusCodes.Good
                ? result.Value is not { Type: UaBuiltInType.Double, IsArray: false } value || value.GetDouble() != expected
                : result.Value is not (null or { Type: UaBuiltInType.Null })))
            throw new InvalidOperationException("The value read did not enforce the active role permissions.");
    }
}
