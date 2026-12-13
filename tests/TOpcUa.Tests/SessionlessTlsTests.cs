using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>真实TouchSocket TLS验证无会话Binary、JSON和WebApi调用及HTTP认证映射，不使用伪造网络标记。</summary>
public sealed class SessionlessTlsTests
{
    /// <summary>固定测试颁发的访问凭据仅本例服务器接受，不是生产默认密码或系统认证状态。</summary>
    private const string AccessToken = "sessionless-issued-test-token";

    /// <summary>三种消息映射都直接调用源生成服务，访问令牌与上游身份共用准确授权，不创建Session或UASC。</summary>
    [TestCase(UaServiceMessageEncoding.Binary, UaHttpServiceMapping.Message)]
    [TestCase(UaServiceMessageEncoding.Json, UaHttpServiceMapping.Message)]
    [TestCase(UaServiceMessageEncoding.Json, UaHttpServiceMapping.WebApi)]
    public async Task AllHttpsMappingsReadAndWriteWithAValidatedAccessToken(UaServiceMessageEncoding encoding, UaHttpServiceMapping mapping)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fixture = new HttpsTouchSocketClientFixture();
        var validations = 0;
        await fixture.StartAsync(encoding, budget.Token, mapping: mapping, sessionless: new()
        {
            ValidateAccessToken = (token, _) =>
            {
                Interlocked.Increment(ref validations);
                return ValueTask.FromResult(token == AccessToken
                    ? new UaSessionlessIdentity(UserTokenType.IssuedToken, "tls-operator", DateTimeOffset.UtcNow.AddMinutes(1)) : null);
            }
        });
        using var http = fixture.CreateClient(mapping: mapping);
        await using var client = new UaHttpsTransport(fixture.Endpoint, http, new()
        {
            MessageEncoding = encoding,
            ServiceMapping = mapping,
            JsonContext = fixture.Server.AddressSpace.TextEncodingContext,
            AuthenticationToken = new(AccessToken)
        });
        var read = new ReadRequest
        {
            NodesToRead = new[] { new ReadValueId { NodeId = HttpsTouchSocketClientFixture.ValueId,
            AttributeId = UaAttributeIds.Value } }
        };
        Assert.That(HttpsClientTests.Value(await client.ReadAsync(read, budget.Token)), Is.EqualTo(19));
        var changed = await client.WriteAsync(new()
        {
            NodesToWrite = new[] { new WriteValue { NodeId = HttpsTouchSocketClientFixture.ValueId,
            AttributeId = UaAttributeIds.Value, Value = new(UaVariant.FromInt32(81)) } }
        }, budget.Token);
        Assert.That(changed.Results, Is.EqualTo(new[] { UaStatusCodes.Good }));
        Assert.That(HttpsClientTests.Value(await client.ReadAsync(read, budget.Token)), Is.EqualTo(81));
        Assert.That(validations, Is.EqualTo(3));
        Assert.That(read.RequestHeader?.AuthenticationToken.IsNull ?? true, Is.True);
        await using var denied = new UaHttpsTransport(fixture.Endpoint, http, new()
        {
            MessageEncoding = encoding,
            ServiceMapping = mapping,
            JsonContext = fixture.Server.AddressSpace.TextEncodingContext,
            AuthenticationToken = new("rejected-token")
        });
        var error = await Assert.ThrowsAsync<UaException>(async () => await denied.WriteAsync(new()
        {
            NodesToWrite = new[] { new WriteValue
            { NodeId = HttpsTouchSocketClientFixture.ValueId, AttributeId = UaAttributeIds.Value, Value = new(UaVariant.FromInt32(999)) } }
        }, budget.Token));
        Assert.That(error!.StatusCode, Is.EqualTo(UaStatusCodes.BadIdentityTokenRejected));
        Assert.That(HttpsClientTests.Value(await client.ReadAsync(read, budget.Token)), Is.EqualTo(81));
        Assert.That(fixture.Posts, Is.EqualTo(5));
    }

    /// <summary>HTTP认证只接受宿主实际验证的Bearer凭据；伪造用户头或失效Session不能获取同一主体。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task UpstreamHttpIdentityDoesNotTrustUserHeadersOrReplaceASession(bool bearer)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        UaAuthenticatedUser? observed = null;
        await using var fixture = new HttpsTouchSocketClientFixture(server: new()
        {
            Authorization = new()
            {
                ResolveRoles = user => { observed = user; return Array.Empty<UaNodeId>(); }
            }
        });
        var securedValue = new UaNodeId("UpstreamIdentityValue", 1);
        fixture.Server.AddressSpace.AddNode(new(securedValue, NodeClass.Variable, new(1, "UpstreamValue"), default, UaNodeIds.Int32,
            new(UaVariant.FromInt32(19)), options: new()
            {
                RolePermissions = new[] { new RolePermissionType
                { RoleId = UaNodeIds.WellKnownRoleAuthenticatedUser, Permissions = PermissionType.Read } }
            }));
        var validations = 0;
        await fixture.StartAsync(UaServiceMessageEncoding.Json, budget.Token, mapping: UaHttpServiceMapping.WebApi,
            allowAnonymous: false, sessionless: new() { AllowAnonymous = true }, identityProvider: (session, context, token) =>
        {
            Interlocked.Increment(ref validations);
            Assert.That(session.UseSsl, Is.True);
            Assert.That(token.CanBeCanceled, Is.True);
            var header = context.Request.Headers.Get("Authorization");
            return ValueTask.FromResult(header.Count == 1 && header[0] == "Bearer " + AccessToken
                ? new UaSessionlessIdentity(UserTokenType.IssuedToken, "http-operator", DateTimeOffset.UtcNow.AddMinutes(1)) : null);
        });
        var headers = new Dictionary<string, string> { ["X-User"] = "http-operator" };
        if (bearer) headers.Add("Authorization", new AuthenticationHeaderValue("Bearer", AccessToken).ToString());
        using var http = fixture.CreateClient(mapping: UaHttpServiceMapping.WebApi, requestHeaders: headers);
        headers["Authorization"] = "Bearer changed-after-pool-creation";
        await using var client = new UaHttpsTransport(fixture.Endpoint, http, new()
        {
            MessageEncoding = UaServiceMessageEncoding.Json,
            ServiceMapping = UaHttpServiceMapping.WebApi,
            JsonContext = fixture.Server.AddressSpace.TextEncodingContext
        });
        var request = new ReadRequest
        {
            NodesToRead = new[] { new ReadValueId { NodeId = securedValue,
            AttributeId = UaAttributeIds.Value } }
        };
        if (bearer)
        {
            Assert.That(HttpsClientTests.Value(await client.ReadAsync(request, budget.Token)), Is.EqualTo(19));
            Assert.That(observed!.Value.Subject, Is.EqualTo("http-operator"));
            Assert.That(observed.Value.SessionToken.IsNull, Is.True);
            Assert.That(observed.Value.ApplicationUri, Is.Null);
        }
        else
        {
            var denied = await Assert.ThrowsAsync<UaException>(async () => await client.ReadAsync(request, budget.Token));
            Assert.That(denied!.StatusCode, Is.EqualTo(UaStatusCodes.BadIdentityTokenInvalid));
            Assert.That(observed, Is.Null);
        }
        Assert.That(validations, Is.EqualTo(1));
        request.RequestHeader = new() { AuthenticationToken = new(Guid.NewGuid()) };
        var expiredSession = await Assert.ThrowsAsync<UaException>(async () => await client.ReadAsync(request, budget.Token));
        Assert.That(expiredSession!.StatusCode, Is.EqualTo(UaStatusCodes.BadSessionIdInvalid));
        Assert.That(validations, Is.EqualTo(1));
        Assert.That(fixture.Posts, Is.EqualTo(2));
        Assert.That(fixture.Connections, Has.Count.EqualTo(1));
    }

    /// <summary>真实HTTP路由和文档都只能公开规范八项，详细schema仍保留标准结构，排除服务在正文前返回404。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task SessionlessRouteSetAndOpenApiDocumentExposeTheSameEightServices(bool schemas)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fixture = new HttpsTouchSocketClientFixture();
        await fixture.StartAsync(UaServiceMessageEncoding.Json, budget.Token, mapping: UaHttpServiceMapping.WebApi,
            openApi: true, openApiSchemas: schemas, sessionless: new() { AllowAnonymous = true }, serviceSet: UaWebApiServiceSet.Sessionless);
        await using (var wire = new HttpsWireConnection())
        {
            await wire.ConnectAsync(fixture.Endpoint, fixture.Certificate, budget.Token);
            await wire.SendAsync("GET /ua/api/openapi.json HTTP/1.1\r\nHost: " + fixture.Endpoint.Authority + "\r\n\r\n", budget.Token);
            var response = await wire.ReadResponseAsync(budget.Token);
            Assert.That(response.Header, Does.StartWith("HTTP/1.1 200"));
            using var document = JsonDocument.Parse(response.Body);
            Assert.That(document.RootElement.GetProperty("paths").EnumerateObject().Select(item => item.Name), Is.EquivalentTo(new[]
                { "/read", "/write", "/historyread", "/historyupdate", "/call", "/browse", "/browsenext", "/translate" }));
            Assert.That(document.RootElement.TryGetProperty("components", out var components), Is.EqualTo(schemas));
            if (schemas)
            {
                Assert.That(components.GetProperty("schemas").TryGetProperty("ReadRequest", out _), Is.True);
                Assert.That(components.GetProperty("schemas").TryGetProperty("CreateSessionRequest", out _), Is.False);
                Assert.That(components.GetProperty("schemas").GetProperty("RequestHeader").GetProperty("properties")
                    .GetProperty("AuthenticationToken").GetProperty("format").GetString(), Is.EqualTo("UaNodeId"));
            }
        }
        await using (var wire = new HttpsWireConnection())
        {
            await wire.ConnectAsync(fixture.Endpoint, fixture.Certificate, budget.Token);
            await wire.SendAsync("POST /ua/api/createsession HTTP/1.1\r\nHost: " + fixture.Endpoint.Authority
                + "\r\nContent-Type: application/json\r\nContent-Length: 1000\r\n\r\n", budget.Token);
            var refused = await wire.ReadResponseAsync(budget.Token);
            Assert.That(refused.Header, Does.StartWith("HTTP/1.1 404"));
            Assert.That(refused.Body, Is.Empty);
            Assert.That(await wire.Stream.ReadAsync(new byte[1], budget.Token), Is.Zero);
        }
        using var http = fixture.CreateClient(mapping: UaHttpServiceMapping.WebApi);
        await using var client = new UaHttpsTransport(fixture.Endpoint, http, new()
        {
            MessageEncoding = UaServiceMessageEncoding.Json,
            ServiceMapping = UaHttpServiceMapping.WebApi,
            JsonContext = fixture.Server.AddressSpace.TextEncodingContext
        });
        Assert.That(HttpsClientTests.Value(await client.ReadAsync(new()
        {
            NodesToRead = new[] { new ReadValueId
            { NodeId = HttpsTouchSocketClientFixture.ValueId, AttributeId = UaAttributeIds.Value } }
        }, budget.Token)), Is.EqualTo(19));
    }
}
