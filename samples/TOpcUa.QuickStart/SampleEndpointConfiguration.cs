using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.QuickStart;

/// <summary>同一服务器共享两地址、三种安全策略与明确的用户名认证设置。</summary>
internal static class SampleEndpointConfiguration
{
    /// <summary>三个客户端分别选择各自策略，交替写入及跨地址读回同一节点。</summary>
    internal static async Task RunAsync(string first, string second, string directory, bool acceptUntrusted,
        CancellationToken cancellationToken)
    {
        var policies = new[] { UaSecurityPolicies.Basic256Sha256, UaSecurityPolicies.Aes128_Sha256_RsaOaep,
            UaSecurityPolicies.Aes256_Sha256_RsaPss };
        var names = new[] { "Basic256Sha256", "Aes128_Sha256_RsaOaep", "Aes256_Sha256_RsaPss" };
        using var credential = new SampleUserName();
        using var serverSecurity = new SampleSecurity(directory, "SignAndEncrypt", true, acceptUntrusted: acceptUntrusted);
        await using var server = serverSecurity.CreateServer(SampleUserName.Validate,
            additionalSecurityPolicyUris: policies[1..], allowAnonymous: false);
        SampleModel.Install(server);
        await server.StartAsync(new[] { first, second }, cancellationToken);
        for (var index = 0; index < policies.Length; index++)
        {
            using var security = new SampleSecurity(directory, "SignAndEncrypt", false, names[index], acceptUntrusted);
            await using var writer = security.CreateClient(credential.ClientIdentity);
            await writer.ConnectAsync(first, cancellationToken);
            await writer.OpenSessionAsync(cancellationToken);
            await using var reader = security.CreateClient(credential.ClientIdentity);
            await reader.ConnectAsync(second, cancellationToken);
            await reader.OpenSessionAsync(cancellationToken);
            var endpoints = await reader.GetEndpointsAsync(new(), cancellationToken);
            if (endpoints.Endpoints?.Length != policies.Length * 2
                || endpoints.Endpoints.Any(static endpoint => endpoint.UserIdentityTokens == null
                    || endpoint.UserIdentityTokens.Any(static token => token.TokenType == UserTokenType.Anonymous)))
                throw new InvalidOperationException("The endpoint or identity configuration did not match the server.");
            var expected = 50d + index;
            var written = await writer.WriteAsync(new()
            {
                NodesToWrite = new[] { new WriteValue
            {
                NodeId = SampleModel.SetpointId, AttributeId = UaAttributeIds.Value,
                Value = new UaDataValue(UaVariant.FromDouble(expected))
            } }
            }, cancellationToken);
            if (written.Results?.Single() != UaStatusCodes.Good)
                throw new InvalidOperationException("The configured endpoint write failed.");
            var read = await reader.ReadAsync(new()
            {
                NodesToRead = new[] { new ReadValueId
            {
                NodeId = SampleModel.SetpointId, AttributeId = UaAttributeIds.Value
            } }
            }, cancellationToken);
            if (read.Results?.Single() is not { StatusCode: UaStatusCodes.Good, Value: { } value }
                || value.GetDouble() != expected)
                throw new InvalidOperationException("The endpoints did not share the same address space.");
            Console.WriteLine($"PASS: {names[index]}; shared value={expected}; endpoints={endpoints.Endpoints.Length}; identity=UserName.");
        }
    }

    /// <summary>双侧显式允许None用户名，服务端关闭匿名；凭据拥有者在客户端退出后清零。</summary>
    internal static async Task RunUnsecuredAsync(string endpoint, CancellationToken cancellationToken)
    {
        using var credential = new SampleUserName();
        await using var server = new UaServer(SampleModel.ApplicationUri)
        {
            AllowAnonymous = false,
            AllowUnsecuredUserName = true,
            UserNameValidator = SampleUserName.Validate
        };
        SampleModel.Install(server);
        await server.StartAsync(endpoint, cancellationToken);
        var selection = await UaEndpointSelector.DiscoverAsync(new[] { endpoint }, new()
        {
            SecurityPolicies = new[] { UaSecurityPolicies.None },
            SecurityModes = new[] { MessageSecurityMode.None },
            UserTokenType = UserTokenType.UserName,
            AllowUnsecuredUserName = true,
            ServerApplicationUri = SampleModel.ApplicationUri
        }, cancellationToken);
        await using var client = new UaClient { UserIdentity = credential.ClientIdentity, AllowUnsecuredUserName = true };
        await client.ConnectAsync(selection.ConnectUrl.AbsoluteUri, cancellationToken);
        await client.OpenSessionAsync(cancellationToken);
        var read = await client.ReadAsync(new()
        {
            NodesToRead = new[] { new ReadValueId
        {
            NodeId = SampleModel.SetpointId, AttributeId = UaAttributeIds.Value
        } }
        }, cancellationToken);
        if (read.Results?.Single().StatusCode != UaStatusCodes.Good)
            throw new InvalidOperationException("The explicit None username session could not read the value.");
        Console.WriteLine("PASS: explicit None username session; anonymous disabled.");
    }
}
