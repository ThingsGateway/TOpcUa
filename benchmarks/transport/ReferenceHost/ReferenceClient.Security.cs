using System;
using System.IO;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

using OfficialCertificate = Opc.Ua.Security.Certificates.Certificate;

namespace TOpcUa.TransportBenchmarks;

/// <summary>官方原生服务执行相同权限变更及未知证书拒绝合同。</summary>
internal sealed partial class ReferenceClient
{
    /// <summary>未知证书使用独立通道；合法会话和权限恢复均验证真实业务数值。</summary>
    private async ValueTask SecurityWorkloadAsync(int iteration, CancellationToken cancellationToken)
    {
        if (!_settings.IsProtected) throw new InvalidOperationException("Security workloads require a protected endpoint.");
        if (_workload == "SecurityTrustReject")
        {
            using var certificate = new OfficialCertificate(File.ReadAllBytes(Path.Combine(_settings.PkiDirectory!, "untrusted.pfx")),
                (string?)null, X509KeyStorageFlags.EphemeralKeySet | X509KeyStorageFlags.Exportable);
            var rejected = false;
            try
            {
                using var client = await OpenBenchmarkChannelAsync(cancellationToken, certificate);
                var response = await client.TransportChannel.SendRequestAsync(new GetEndpointsRequest
                { RequestHeader = new RequestHeader { Timestamp = DateTimeUtc.Now, TimeoutHint = 10000 }, EndpointUrl = _endpoint! }, cancellationToken);
                Good(response.ResponseHeader.ServiceResult);
            }
            catch (ServiceResultException error) when (error.StatusCode == StatusCodes.BadCertificateUntrusted
                || error.StatusCode == StatusCodes.BadSecurityChecksFailed || error.StatusCode == StatusCodes.BadSecureChannelClosed
                || error.StatusCode == StatusCodes.BadConnectionClosed)
            { rejected = true; }
            if (!rejected) throw new InvalidOperationException("An untrusted application certificate was accepted.");
            await ReadValuesAsync(0, 0, cancellationToken);
            return;
        }
        var initial = VariableValue(iteration, 0);
        await WriteSecurityValueAsync(initial, StatusCodes.Good, cancellationToken);
        try
        {
            await SetSecurityPermissionsAsync(true, false, cancellationToken);
            await WriteSecurityValueAsync(initial + .5, StatusCodes.BadUserAccessDenied, cancellationToken);
            await ReadSecurityValueAsync(initial, StatusCodes.Good, cancellationToken);
            await SetSecurityPermissionsAsync(false, true, cancellationToken);
            await ReadSecurityValueAsync(initial, StatusCodes.BadUserAccessDenied, cancellationToken);
            await WriteSecurityValueAsync(initial + 1, StatusCodes.Good, cancellationToken);
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await SetSecurityPermissionsAsync(true, true, cleanup.Token);
        }
        await ReadSecurityValueAsync(initial + 1, StatusCodes.Good, cancellationToken);
    }

    /// <summary>官方结构数组通过 RolePermissions 属性写入真实节点，响应逐项要求成功。</summary>
    private async ValueTask SetSecurityPermissionsAsync(bool read, bool write, CancellationToken cancellationToken)
    {
        var response = (WriteResponse)await _discovery!.TransportChannel.SendRequestAsync(new WriteRequest
        {
            RequestHeader = Header(),
            NodesToWrite = new[] { new WriteValue
            { NodeId = _nodes[0], AttributeId = Attributes.RolePermissions,
                Value = new DataValue(Variant.FromStructure(ReferenceSecurity.Permissions(read, write))) } }
        }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        RequireStatuses(response.Results, 1);
    }

    /// <summary>成功与拒绝均提交完整官方写请求，禁止用客户端权限预判替代服务执行。</summary>
    private async ValueTask WriteSecurityValueAsync(double value, StatusCode expectedStatus, CancellationToken cancellationToken)
    {
        var response = (WriteResponse)await _discovery!.TransportChannel.SendRequestAsync(new WriteRequest
        {
            RequestHeader = Header(),
            NodesToWrite = new[] { new WriteValue
            { NodeId = _nodes[0], AttributeId = Attributes.Value, Value = new DataValue(Variant.From(value)) } }
        }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        if (response.Results.Count != 1 || response.Results[0] != expectedStatus)
            throw new InvalidOperationException("The value write did not enforce the active role permissions.");
    }

    /// <summary>拒绝响应要求空值，成功响应核对完整标量及时间戳合同。</summary>
    private async ValueTask ReadSecurityValueAsync(double expected, StatusCode expectedStatus, CancellationToken cancellationToken)
    {
        var response = (ReadResponse)await _discovery!.TransportChannel.SendRequestAsync(new ReadRequest
        {
            RequestHeader = Header(),
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { new ReadValueId { NodeId = _nodes[0], AttributeId = Attributes.Value } }
        }, cancellationToken);
        Good(response.ResponseHeader.ServiceResult);
        if (response.Results.Count != 1) throw new InvalidOperationException("The permission read response is incomplete.");
        var result = response.Results[0];
        var value = result.WrappedValue;
        if (result.StatusCode != expectedStatus || result.SourceTimestamp != default || result.ServerTimestamp != default
            || (expectedStatus == StatusCodes.Good
                ? value.TypeInfo.BuiltInType != BuiltInType.Double || value.TypeInfo.ValueRank != ValueRanks.Scalar || value.GetDouble() != expected
                : !value.IsNull))
            throw new InvalidOperationException("The value read did not enforce the active role permissions.");
    }
}
