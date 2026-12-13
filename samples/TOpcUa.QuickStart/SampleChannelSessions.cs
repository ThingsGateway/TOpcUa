using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.QuickStart;

/// <summary>展示同一真实UASC上的两个显式Session与客户端默认会话并存及独立关闭。</summary>
internal static class SampleChannelSessions
{
    /// <summary>回环示例显式选择None/Anonymous；低层Session传输的创建和激活均使用源生成服务。</summary>
    internal static async Task RunAsync(string endpoint, CancellationToken cancellationToken)
    {
        await using var server = new UaServer(SampleModel.ApplicationUri);
        SampleModel.Install(server);
        await server.StartAsync(endpoint, cancellationToken);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, cancellationToken);
        var first = await CreateAsync(client, "First", cancellationToken);
        var second = await CreateAsync(client, "Second", cancellationToken);
        if (first.SessionId == second.SessionId || first.AuthenticationToken == second.AuthenticationToken)
            throw new InvalidOperationException("The server did not allocate independent sessions.");
        var one = client.CreateSessionTransport(first.AuthenticationToken);
        var two = client.CreateSessionTransport(second.AuthenticationToken);
        await ActivateAsync(two, cancellationToken);
        await ActivateAsync(one, cancellationToken);
        await client.OpenSessionAsync(cancellationToken);
        var defaultToken = client.AuthenticationToken;
        await RequireSetpointAsync(one, cancellationToken);
        await RequireSetpointAsync(two, cancellationToken);
        await one.CloseSessionAsync(new() { DeleteSubscriptions = true }, cancellationToken);
        try
        {
            await RequireSetpointAsync(one, cancellationToken);
            throw new InvalidOperationException("The closed session was accepted.");
        }
        catch (UaException error) when (error.StatusCode == UaStatusCodes.BadSessionIdInvalid) { }
        await RequireSetpointAsync(two, cancellationToken);
        await RequireSetpointAsync(client, cancellationToken);
        await two.CloseSessionAsync(new() { DeleteSubscriptions = true }, cancellationToken);
        if (client.AuthenticationToken != defaultToken)
            throw new InvalidOperationException("Closing another session changed the default session.");
        await RequireSetpointAsync(client, cancellationToken);
        await client.CloseSessionAsync(new() { DeleteSubscriptions = true }, cancellationToken);
        Console.WriteLine("PASS: three sessions shared one channel; independent close preserved Setpoint 42.5 in the surviving sessions.");
    }

    /// <summary>空认证传输只负责创建；返回的令牌随后绑定新的固定Session传输，不切换客户端默认认证。</summary>
    private static ValueTask<CreateSessionResponse> CreateAsync(UaClient client, string name, CancellationToken cancellationToken)
        => client.CreateSessionTransport().CreateSessionAsync(new()
        {
            ClientDescription = new() { ApplicationUri = client.ApplicationUri, ApplicationName = new("Channel sessions"), ApplicationType = ApplicationType.Client },
            EndpointUrl = client.Endpoint!.AbsoluteUri,
            SessionName = name,
            RequestedSessionTimeout = 60000
        }, cancellationToken);

    /// <summary>此示例的None端点显式使用匿名令牌；安全通道上的应用签名由低层Session调用方提供。</summary>
    private static ValueTask<ActivateSessionResponse> ActivateAsync(IUaServiceTransport transport, CancellationToken cancellationToken)
        => transport.ActivateSessionAsync(new()
        {
            UserIdentityToken = UaMessageEncoding.EncodeExtension(
            new AnonymousIdentityToken { PolicyId = "anonymous" })
        }, cancellationToken);

    /// <summary>关闭前后均核对标准逐项状态和准确业务值，连接在线不能代替服务成功。</summary>
    private static async Task RequireSetpointAsync(IUaServiceTransport transport, CancellationToken cancellationToken)
    {
        var response = await transport.ReadAsync(new()
        {
            NodesToRead = new[] { new ReadValueId {
            NodeId = SampleModel.SetpointId, AttributeId = UaAttributeIds.Value } }
        }, cancellationToken);
        var value = response.Results!.Single();
        if (value.StatusCode != UaStatusCodes.Good || value.Value?.GetDouble() != 42.5)
            throw new InvalidOperationException("The session did not read Setpoint 42.5.");
    }
}
