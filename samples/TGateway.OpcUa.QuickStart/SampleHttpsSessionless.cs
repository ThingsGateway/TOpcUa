using System;
using System.Net.Http;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Https;
using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.QuickStart;

/// <summary>连接显式允许匿名的八路由WebApi例子，源生成Read/Write直接消费真实节点，不创建Session。</summary>
internal static class SampleHttpsSessionless
{
    /// <summary>与独立HTTPS例子一致的业务身份，标准属性和类型只引用生成常量。</summary>
    private static readonly UaNodeId ValueId = new("HttpsSampleValue", 1);

    /// <summary>示例明确知道服务器的URI目录，实际业务使用对应部署模型的准确目录。</summary>
    private static readonly UaTextEncodingContext Context = new(new[] { UaBinarySchema.UaNamespaceUri, "urn:TGateway.OpcUa:HttpsSample" });

    /// <summary>固定TLS目标和信任后读取、加一写入并回读，失败返回异常且不重发具有副作用的服务。</summary>
    internal static async Task RunAsync(string endpointUrl, string? trustRootPath, CancellationToken cancellationToken)
    {
        var endpoint = new Uri(endpointUrl, UriKind.Absolute);
        using var root = trustRootPath == null ? null : X509CertificateLoader.LoadCertificateFromFile(trustRootPath);
        using var handler = new UaTouchSocketHttpHandler(endpoint, new() { TrustedRoot = root, ServiceMapping = UaHttpServiceMapping.WebApi });
        using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        await using var client = new UaHttpsTransport(endpoint, http, new() { MessageEncoding = UaServiceMessageEncoding.Json,
            ServiceMapping = UaHttpServiceMapping.WebApi, JsonContext = Context });
        var request = new ReadRequest { NodesToRead = new[] { new ReadValueId { NodeId = ValueId, AttributeId = UaAttributeIds.Value } } };
        var before = ReadValue(await client.ReadAsync(request, cancellationToken));
        var expected = checked(before + 1);
        var write = await client.WriteAsync(new() { NodesToWrite = new[] { new WriteValue
            { NodeId = ValueId, AttributeId = UaAttributeIds.Value, Value = new(UaVariant.FromInt32(expected)) } } }, cancellationToken);
        if (write.Results is not { Length: 1 } || write.Results[0] != UaStatusCodes.Good)
            throw new InvalidOperationException("The sessionless WebApi write did not succeed.");
        var after = ReadValue(await client.ReadAsync(request, cancellationToken));
        if (after != expected) throw new InvalidOperationException("The sessionless WebApi value did not match the write.");
        Console.WriteLine($"WebApi sessionless read/write: {ValueId}; {before} -> {after}; no Session created.");
    }

    /// <summary>完整检查唯一结果的状态和实际整数类型，坏品质或空值不能伪装为读取成功。</summary>
    private static int ReadValue(ReadResponse response)
    {
        if (response.Results is not { Length: 1 } || response.Results[0].StatusCode != UaStatusCodes.Good
            || response.Results[0].Value is not { Type: UaBuiltInType.Int32 } value)
            throw new InvalidOperationException("The sessionless WebApi read did not return an Int32 value.");
        return value.GetInt32();
    }
}
