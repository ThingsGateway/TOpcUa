using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>无会话验收使用真实Foundation TCP与独立PKI，拥有本例全部客户端、端口及取消期限。</summary>
internal sealed class TcpSessionlessFixture : IAsyncDisposable
{
    /// <summary>业务身份使用可读字符串，不与任何标准命名空间数值身份重叠。</summary>
    internal static readonly UaNodeId ValueId = new("Sessionless.Value", 1);
    /// <summary>普通Session与不同无会话主体共用的真实方法对象。</summary>
    internal static readonly UaNodeId RootId = new("Sessionless.Root", 1);
    /// <summary>异步方法的稳定身份用于精确安排交错，不借助日志或反射。</summary>
    internal static readonly UaNodeId MethodId = new("Sessionless.Method", 1);
    /// <summary>显式授予的业务角色不依赖匿名或应用隐式角色。</summary>
    internal static readonly UaNodeId RoleId = new("Sessionless.Operator", 1);
    /// <summary>原始业务值用于拒绝后的后继读取校验。</summary>
    internal const int InitialValue = 41;
    /// <summary>客户端和服务器的应用证明只属于本例。</summary>
    private readonly SecurityHandshakeFixture _security = new();
    /// <summary>按创建顺序登记已拥有客户端，部分连接失败也能统一收尾。</summary>
    private readonly List<UaClient> _clients = new();
    /// <summary>测试的硬上限同时传入屏障及所有网络调用。</summary>
    private readonly CancellationTokenSource _budget = new(TimeSpan.FromSeconds(40));
    /// <summary>实际通道模式固定，不由待测请求字段决定。</summary>
    private readonly MessageSecurityMode _mode;
    /// <summary>策略参数同时用于真实双方握手。</summary>
    private readonly string _policy;
    /// <summary>运行时及身份到期使用相同可注入时钟。</summary>
    internal TimeProvider Clock { get; }
    /// <summary>地址空间与入口共同使用被测正式服务器。</summary>
    internal UaServer Server { get; }
    /// <summary>每例独立分配环回端口。</summary>
    internal string Endpoint { get; } = SecurityHandshakeFixture.AllocateEndpoint();
    /// <summary>调用与屏障不得脱离本例预算。</summary>
    internal CancellationToken Token => _budget.Token;

    /// <summary>只启用调用方指定的入口和授权，普通会话路径仍使用正式匿名激活。</summary>
    internal TcpSessionlessFixture(UaTcpSessionlessOptions? options = null, MessageSecurityMode mode = MessageSecurityMode.SignAndEncrypt,
        UaAuthorizationOptions? authorization = null, TimeProvider? clock = null, IUaHistoryStore? history = null,
        UaHistoryOptions? historyOptions = null, string policy = UaSecurityPolicies.Basic256Sha256)
    {
        _mode = mode; _policy = policy; Clock = clock ?? _security.Clock;
        Server = new(SecurityHandshakeFixture.ServerUri, Clock)
        {
            Sessionless = options,
            Security = mode == MessageSecurityMode.None ? null : _security.ServerOptions(mode, policyUri: policy),
            Authorization = authorization,
            HistoryStore = history,
            HistoryOptions = historyOptions ?? new()
        };
        Server.AddressSpace.AddNode(new(ValueId, NodeClass.Variable, new(1, "Value"), default, UaNodeIds.Int32,
            new(UaVariant.FromInt32(InitialValue)), writable: true));
        Server.AddressSpace.AddNode(new(RootId, NodeClass.Object, new(1, "Root"), default));
        Server.AddressSpace.AddReference(RootId, UaNodeIds.HasComponent, ValueId);
    }

    /// <summary>监听建立完成后才允许客户端开始真实HEL与OPN。</summary>
    internal ValueTask StartAsync() => Server.StartAsync(Endpoint, Token);

    /// <summary>仅建立安全通道，不偷偷创建Session；需要共存时由测试明确激活。</summary>
    internal async ValueTask<UaClient> ConnectAsync()
    {
        var client = new UaClient
        {
            ApplicationUri = SecurityHandshakeFixture.ClientUri,
            TimeProvider = Clock,
            Security = _mode == MessageSecurityMode.None ? null : _security.ClientOptions(_mode, _policy),
            OperationTimeout = 10000
        };
        _clients.Add(client);
        await client.ConnectAsync(Endpoint, Token);
        return client;
    }

    /// <summary>有界用户证明供每次正式认证独立使用，不把输入令牌当作Session身份。</summary>
    internal UaSessionlessIdentity Identity(string subject = "operator") => new(UserTokenType.IssuedToken, subject, Clock.GetUtcNow().AddMinutes(2));

    /// <summary>原始线协议注入复用正式内部传输，只为验证客户端预检拒绝之外的服务端边界。</summary>
    internal static IUaServiceTransport Wire(UaClient client, UaNodeId token) => new UaTcpSessionlessTransport(client, (IClientChannel)client.Channel!, token);

    /// <summary>所有读取都通过源生成服务及真实UASC，不能直接访问服务器当前值代替网络结果。</summary>
    internal static ReadRequest Read(UaNodeId? node = null) => new()
    {
        NodesToRead = new[] { new ReadValueId
        { NodeId = node ?? ValueId, AttributeId = UaAttributeIds.Value } }
    };

    /// <summary>方法请求在业务屏障前通过原对象与方法关系解析。</summary>
    internal static CallRequest Call() => new() { MethodsToCall = new[] { new CallMethodRequest { ObjectId = RootId, MethodId = MethodId } } };

    /// <summary>只有唯一Good结果及真实标量才可记为成功，故障不得用默认值掩盖。</summary>
    internal static int Value(ReadResponse response)
    {
        Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo(UaStatusCodes.Good));
        var result = response.Results!.Single(); Assert.That(result.StatusCode, Is.EqualTo(UaStatusCodes.Good));
        return result.Value!.Value.GetInt32();
    }

    /// <summary>先关闭客户端再排空服务器，最后释放借用的PKI；失败时仍执行其余资源收尾。</summary>
    public async ValueTask DisposeAsync()
    {
        try { foreach (var client in _clients) await client.DisposeAsync(); }
        finally
        {
            try { await Server.DisposeAsync(); }
            finally { _security.Dispose(); _budget.Dispose(); }
        }
    }
}
