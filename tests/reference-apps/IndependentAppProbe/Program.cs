using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;
using TGateway.OpcUa.QuickStart;

namespace TGateway.OpcUa.ReferenceApplications;

/// <summary>
/// 通过独立进程对接未经修改的官方参考应用，当前只验收明确的 None/匿名基础协议子集。
/// </summary>
internal static class Program
{
    /// <summary>
    /// 官方参考模型的稳定命名空间，实际索引必须从服务器读取。
    /// </summary>
    private const string ReferenceNamespace = "http://opcfoundation.org/Quickstarts/ReferenceServer";

    /// <summary>
    /// 明确选择本轮验收的无保护策略，不从服务器最强策略推断支持范围。
    /// </summary>
    private const string NonePolicy = "http://opcfoundation.org/UA/SecurityPolicy#None";

    /// <summary>
    /// 当前宿主只接受一个方向和一个独占端点，业务错误保持非零退出。
    /// </summary>
    private static async Task<int> Main(string[] args)
    {
        try
        {
            if (args.Length != 2 || args[0] is not ("client" or "server"))
            {
                throw new ArgumentException("Usage: IndependentAppProbe client|server opc.tcp://host:port/path");
            }

            VerifyIdentity();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            if (args[0] == "server")
            {
                await using var server = new UaServer(SampleModel.ApplicationUri);
                SampleModel.Install(server);
                await server.StartAsync(args[1], timeout.Token);
                Console.WriteLine($"Listening: {args[1]}; security=None; identity=Anonymous.");
                await Console.In.ReadLineAsync(timeout.Token);
            }
            else
            {
                await VerifyReferenceServerAsync(args[1], timeout.Token);
                Console.WriteLine("PASS: original reference server namespace, browse, exact Int32/UInt64 writes, rejected writes, unknown node and session recreation.");
            }

            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
    }

    /// <summary>
    /// 身份由运行器在启动前冻结，原生结果同时要求动态代码关闭。
    /// </summary>
    private static void VerifyIdentity()
    {
#if UA_APP_NATIVE
        var expected = Environment.GetEnvironmentVariable("OPCUA_APP_EXECUTABLE_SHA256");
        var path = Environment.ProcessPath ?? throw new InvalidOperationException("The native process path is unavailable.");
        if (RuntimeFeature.IsDynamicCodeSupported || RuntimeFeature.IsDynamicCodeCompiled)
        {
            throw new InvalidOperationException("The native application probe must run without dynamic-code support.");
        }
#else
        var expected = Environment.GetEnvironmentVariable("OPCUA_APP_CANDIDATE_SHA256");
        var path = typeof(UaClient).Assembly.Location;
#endif
        using var stream = File.OpenRead(path);
        var actual = Convert.ToHexString(SHA256.HashData(stream));
        if (expected == null || !string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The application probe does not match its frozen binary identity.");
        }

        Console.WriteLine($"Candidate: {Path.GetFileName(path)}; SHA256={actual}; dynamic-code-supported={RuntimeFeature.IsDynamicCodeSupported}.");
    }

    /// <summary>
    /// 在官方原始节点上使用固定极值和错误输入，再以独立回读及新会话检查持久的实际状态。
    /// </summary>
    private static async Task VerifyReferenceServerAsync(string endpoint, CancellationToken cancellationToken)
    {
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, cancellationToken);
        var endpoints = await client.GetEndpointsAsync(new GetEndpointsRequest { EndpointUrl = endpoint }, cancellationToken);
        RequireStatus(endpoints.ResponseHeader.ServiceResult, UaStatusCodes.Good);
        if (endpoints.Endpoints == null || !endpoints.Endpoints.Any(item => item.SecurityMode == MessageSecurityMode.None
            && item.SecurityPolicyUri == NonePolicy && item.UserIdentityTokens != null
            && item.UserIdentityTokens.Any(token => token.TokenType == UserTokenType.Anonymous)))
        {
            throw new InvalidOperationException("The original reference server did not advertise the required None/Anonymous endpoint.");
        }

        await client.OpenSessionAsync(cancellationToken);
        var namespaceValues = await ReadAsync(client, new[] { UaNodeIds.NamespaceArray }, cancellationToken);
        RequireStatus(namespaceValues[0].StatusCode, UaStatusCodes.Good);
        if (namespaceValues[0].Value?.Value is not string[] uris)
        {
            throw new InvalidOperationException("The original reference server did not return a String NamespaceArray.");
        }

        var index = Array.IndexOf(uris, ReferenceNamespace);
        if (index <= 0 || index > ushort.MaxValue || Array.LastIndexOf(uris, ReferenceNamespace) != index)
        {
            throw new InvalidOperationException("The original reference model namespace is missing or ambiguous.");
        }

        var ns = checked((ushort)index);
        var integer = new UaNodeId("Scalar_Static_Int32", ns);
        var unsigned = new UaNodeId("Scalar_Static_UInt64", ns);
        var unknown = new UaNodeId("TGateway.OpcUa.ApplicationProbe.Unknown", ns);
        var initial = await ReadAsync(client, new[] { integer, unsigned, unknown }, cancellationToken);
        RequireStatus(initial[0].StatusCode, UaStatusCodes.Good);
        RequireStatus(initial[1].StatusCode, UaStatusCodes.Good);
        RequireStatus(initial[2].StatusCode, UaStatusCodes.BadNodeIdUnknown);
        if (initial[0].Value?.Type != UaBuiltInType.Int32 || initial[1].Value?.Type != UaBuiltInType.UInt64)
        {
            throw new InvalidOperationException("The original reference scalar nodes have unexpected wire types.");
        }

        var browse = await client.BrowseAsync(new BrowseRequest
        {
            NodesToBrowse = new[]
            {
                new BrowseDescription
                {
                    NodeId = new UaNodeId("Scalar_Static", ns),
                    BrowseDirection = BrowseDirection.Forward,
                    ReferenceTypeId = UaNodeIds.Organizes,
                    IncludeSubtypes = true,
                    ResultMask = UaBrowseResultMasks.All
                }
            }
        }, cancellationToken);
        RequireStatus(browse.ResponseHeader.ServiceResult, UaStatusCodes.Good);
        var browsed = browse.Results!.Single();
        RequireStatus(browsed.StatusCode, UaStatusCodes.Good);
        if (browsed.References == null || new[] { integer, unsigned }.Any(id => browsed.References.Count(item => item.NodeId.NodeId == id
            && item.NodeClass == NodeClass.Variable && item.IsForward && item.BrowseName.NamespaceIndex == ns) != 1))
        {
            throw new InvalidOperationException("The original reference model did not expose both expected scalar variables.");
        }

        var write = await client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[]
            {
                Write(integer, UaVariant.FromInt32(int.MaxValue)),
                Write(unsigned, UaVariant.FromUInt64(ulong.MaxValue)),
                Write(unknown, UaVariant.FromInt32(1))
            }
        }, cancellationToken);
        RequireStatus(write.ResponseHeader.ServiceResult, UaStatusCodes.Good);
        if (write.Results == null || !write.Results.SequenceEqual(new[] { UaStatusCodes.Good, UaStatusCodes.Good, UaStatusCodes.BadNodeIdUnknown }))
        {
            throw new InvalidOperationException("The original reference mixed write did not return the exact per-item statuses.");
        }

        var rejected = await client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[] { Write(integer, new UaVariant(UaBuiltInType.String, "invalid")) }
        }, cancellationToken);
        RequireStatus(rejected.ResponseHeader.ServiceResult, UaStatusCodes.Good);
        RequireStatus(rejected.Results!.Single(), UaStatusCodes.BadTypeMismatch);
        RequireValues(await ReadAsync(client, new[] { integer, unsigned }, cancellationToken));
        var oldToken = client.AuthenticationToken;
        var close = await client.CloseSessionAsync(new CloseSessionRequest { DeleteSubscriptions = true }, cancellationToken);
        RequireStatus(close.ResponseHeader.ServiceResult, UaStatusCodes.Good);
        if (!client.AuthenticationToken.IsNull)
        {
            throw new InvalidOperationException("Closing the reference session did not clear local authentication.");
        }

        await client.OpenSessionAsync(cancellationToken);
        if (client.AuthenticationToken.IsNull || client.AuthenticationToken == oldToken)
        {
            throw new InvalidOperationException("The recreated reference session did not receive a new authentication identity.");
        }

        RequireValues(await ReadAsync(client, new[] { integer, unsigned }, cancellationToken));
        close = await client.CloseSessionAsync(new CloseSessionRequest { DeleteSubscriptions = true }, cancellationToken);
        RequireStatus(close.ResponseHeader.ServiceResult, UaStatusCodes.Good);
    }

    /// <summary>
    /// 读取显式请求双方时标，并分别核对服务结果和数量，业务调用方继续核对逐项状态。
    /// </summary>
    private static async Task<UaDataValue[]> ReadAsync(UaClient client, UaNodeId[] ids, CancellationToken cancellationToken)
    {
        var read = await client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Both,
            NodesToRead = ids.Select(id => new ReadValueId { NodeId = id, AttributeId = UaAttributeIds.Value }).ToArray()
        }, cancellationToken);
        RequireStatus(read.ResponseHeader.ServiceResult, UaStatusCodes.Good);
        if (read.Results == null || read.Results.Length != ids.Length)
        {
            throw new InvalidOperationException("The reference application Read returned an unexpected result count.");
        }

        return read.Results;
    }

    /// <summary>
    /// 固定预期同时约束线类型、完整无符号精度和拒绝写入后的原始值。
    /// </summary>
    private static void RequireValues(UaDataValue[] values)
    {
        RequireStatus(values[0].StatusCode, UaStatusCodes.Good);
        RequireStatus(values[1].StatusCode, UaStatusCodes.Good);
        if (values.Length != 2 || values[0].Value?.Type != UaBuiltInType.Int32 || values[0].Value!.Value.GetInt32() != int.MaxValue
            || values[1].Value?.Type != UaBuiltInType.UInt64 || values[1].Value!.Value.GetUInt64() != ulong.MaxValue
            || !values.All(item => item.SourceTimestamp.HasValue && item.ServerTimestamp.HasValue))
        {
            throw new InvalidOperationException("The reference application read-back lost an exact scalar value, type or requested timestamp.");
        }
    }

    /// <summary>
    /// 每个写操作创建独立请求值，标准属性使用生成常量。
    /// </summary>
    private static WriteValue Write(UaNodeId id, UaVariant value)
    {
        return new WriteValue { NodeId = id, AttributeId = UaAttributeIds.Value, Value = new UaDataValue(value) };
    }

    /// <summary>
    /// 精确错误码保证拒绝原因可复核，不把任意异常当作预期协议结果。
    /// </summary>
    private static void RequireStatus(uint actual, uint expected)
    {
        if (actual != expected)
        {
            throw new InvalidOperationException($"Unexpected reference application status: {actual:X8}; expected {expected:X8}.");
        }
    }
}
