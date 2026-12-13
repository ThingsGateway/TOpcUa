using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>
/// 基于源生成密码目录和实际用户策略选择端点，只对无副作用发现请求执行多地址重试。
/// </summary>
public static class UaEndpointSelector
{
    /// <summary>
    /// 仅选择已接入客户端安全通道的 TCP Binary 映射，不能因 URI 同形选入 OpenAPI 端点。
    /// </summary>
    public const string TcpBinaryTransportProfile = "http://opcfoundation.org/UA-Profile/Transport/uatcp-uasc-uabinary";

    /// <summary>
    /// 从现有广告中稳定选择；没有匹配项返回空，不将明确的安全要求降级。
    /// </summary>
    public static UaEndpointSelection? Select(string discoveryUrl, IEnumerable<EndpointDescription> endpoints,
        UaEndpointSelectionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        return SelectCore(ParseUrl(discoveryUrl), endpoints, Snapshot(options ?? new UaEndpointSelectionOptions()));
    }

    /// <summary>
    /// 顺序访问显式发现地址，每个地址独占客户端与总超时；外部取消不会继续尝试下一地址。
    /// </summary>
    public static async ValueTask<UaEndpointSelection> DiscoverAsync(IEnumerable<string> discoveryUrls,
        UaEndpointSelectionOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(discoveryUrls);
        var selectedOptions = Snapshot(options ?? new UaEndpointSelectionOptions());
        var addresses = new List<Uri>();
        foreach (var address in discoveryUrls)
            addresses.Add(ParseUrl(address));
        if (addresses.Count == 0)
            throw new ArgumentException("At least one discovery address is required.", nameof(discoveryUrls));
        var errors = new List<Exception>();
        foreach (var address in addresses)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(selectedOptions.OperationTimeout);
            try
            {
                await using var client = new UaClient
                {
                    Security = selectedOptions.DiscoverySecurity,
                    OperationTimeout = selectedOptions.OperationTimeout,
                    ApplicationUri = selectedOptions.ApplicationUri,
                    TimeProvider = selectedOptions.TimeProvider
                };
                await client.ConnectAsync(address.AbsoluteUri, deadline.Token).ConfigureAwait(false);
                var response = await client.GetEndpointsAsync(new GetEndpointsRequest
                {
                    EndpointUrl = address.AbsoluteUri,
                    LocaleIds = selectedOptions.LocaleIds,
                    ProfileUris = new[] { TcpBinaryTransportProfile }
                }, deadline.Token).ConfigureAwait(false);
                if ((response.ResponseHeader.ServiceResult & UaStatusCodeMasks.Severity) != UaStatusCodes.Good)
                    throw new UaException(response.ResponseHeader.ServiceResult, "Endpoint discovery did not return a successful service result.");
                var selected = SelectCore(address, response.Endpoints ?? Array.Empty<EndpointDescription>(), selectedOptions);
                if (selected != null)
                    return selected;
                errors.Add(new UaException(UaStatusCodes.BadNoMatch, $"No compatible endpoint was advertised by {address.AbsoluteUri}."));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                errors.Add(exception is OperationCanceledException || exception is TimeoutException
                    ? new UaException(UaStatusCodes.BadTimeout, $"Endpoint discovery timed out at {address.AbsoluteUri}.", exception) : exception);
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        throw new AggregateException("None of the discovery addresses produced a compatible endpoint.", errors);
    }

    /// <summary>
    /// 排除无效广告、未实现映射及不可执行身份后，以调用方策略和模式优先级稳定排序。
    /// </summary>
    private static UaEndpointSelection? SelectCore(Uri discoveryUrl, IEnumerable<EndpointDescription> endpoints, UaEndpointSelectionOptions options)
    {
        EndpointDescription? selected = null;
        Uri? connect = null;
        var selectedPolicy = int.MaxValue;
        var selectedMode = int.MaxValue;
        var selectedToken = -1;
        foreach (var endpoint in endpoints)
        {
            if (endpoint == null || endpoint.TransportProfileUri != TcpBinaryTransportProfile
                || !TryUrl(endpoint.EndpointUrl, out var endpointUrl)
                || endpoint.Server is not { ApplicationUri.Length: > 0 } application
                || application.ApplicationType is not (ApplicationType.Server or ApplicationType.ClientAndServer or ApplicationType.DiscoveryServer)
                || options.ServerApplicationUri != null && options.ServerApplicationUri != application.ApplicationUri)
                continue;
            var policyRank = Array.IndexOf(options.SecurityPolicies, endpoint.SecurityPolicyUri);
            var modeRank = Array.IndexOf(options.SecurityModes, endpoint.SecurityMode);
            if (policyRank < 0 || modeRank < 0
                || endpoint.SecurityMode == MessageSecurityMode.None && endpoint.SecurityPolicyUri != UaSecurityPolicies.None
                || endpoint.SecurityMode != MessageSecurityMode.None && (endpoint.SecurityPolicyUri == UaSecurityPolicies.None
                    || endpoint.ServerCertificate is not { Length: > 0 } || UaSecurityPolicy.Find(endpoint.SecurityPolicyUri) is not { IsSupported: true }))
                continue;
            var tokenIndex = -1;
            var tokens = endpoint.UserIdentityTokens ?? Array.Empty<UserTokenPolicy>();
            if (Array.Exists(tokens, static token => token == null))
                continue;
            for (var index = 0; index < tokens.Length; index++)
                if (IsUsableToken(endpoint, tokens[index], options.UserTokenType, options.AllowUnsecuredUserName, options.AllowEncryptedUserName))
                {
                    tokenIndex = index;
                    break;
                }
            if (tokenIndex < 0 || selected != null && (policyRank > selectedPolicy
                || policyRank == selectedPolicy && (modeRank > selectedMode
                    || modeRank == selectedMode && endpoint.SecurityLevel <= selected.SecurityLevel)))
                continue;
            selected = endpoint;
            selectedPolicy = policyRank;
            selectedMode = modeRank;
            selectedToken = tokenIndex;
            connect = options.UseDiscoveryHost ? new UriBuilder(endpointUrl!) { Host = discoveryUrl.Host }.Uri : endpointUrl;
        }
        if (selected == null)
            return null;
        var original = selected.Server;
        var policies = selected.UserIdentityTokens!;
        var copied = new UserTokenPolicy[policies.Length];
        for (var index = 0; index < copied.Length; index++)
        {
            var policy = policies[index];
            copied[index] = new UserTokenPolicy
            {
                PolicyId = policy.PolicyId,
                TokenType = policy.TokenType,
                IssuedTokenType = policy.IssuedTokenType,
                IssuerEndpointUrl = policy.IssuerEndpointUrl,
                SecurityPolicyUri = policy.SecurityPolicyUri
            };
        }
        return new UaEndpointSelection(discoveryUrl, connect!, new EndpointDescription
        {
            EndpointUrl = selected.EndpointUrl,
            Server = new ApplicationDescription
            {
                ApplicationUri = original.ApplicationUri,
                ProductUri = original.ProductUri,
                ApplicationName = original.ApplicationName,
                ApplicationType = original.ApplicationType,
                GatewayServerUri = original.GatewayServerUri,
                DiscoveryProfileUri = original.DiscoveryProfileUri,
                DiscoveryUrls = original.DiscoveryUrls == null ? null : (string[])original.DiscoveryUrls.Clone()
            },
            ServerCertificate = selected.ServerCertificate?.AsSpan().ToArray(),
            SecurityMode = selected.SecurityMode,
            SecurityPolicyUri = selected.SecurityPolicyUri,
            UserIdentityTokens = copied,
            TransportProfileUri = selected.TransportProfileUri,
            SecurityLevel = selected.SecurityLevel
        }, copied[selectedToken]);
    }

    /// <summary>
    /// 身份必须是实际客户端能发送的策略；None 用户名需要显式允许，用户证书始终要求受保护通道。
    /// </summary>
    internal static bool IsUsableToken(EndpointDescription endpoint, UserTokenPolicy? token, UserTokenType requestedType,
        bool allowUnsecuredUserName = false, bool allowEncryptedUserName = false)
    {
        if (token == null || token.TokenType != requestedType || string.IsNullOrEmpty(token.PolicyId))
            return false;
        if (requestedType == UserTokenType.Anonymous)
            return true;
        var uri = string.IsNullOrEmpty(token.SecurityPolicyUri) ? endpoint.SecurityPolicyUri : token.SecurityPolicyUri;
        if (endpoint.SecurityMode == MessageSecurityMode.None)
            return requestedType == UserTokenType.UserName && (uri == UaSecurityPolicies.None ? allowUnsecuredUserName
                : allowEncryptedUserName && endpoint.ServerCertificate is { Length: > 0 } && UaSecurityPolicy.Find(uri) is UaRsaSecurityPolicy);
        return uri == UaSecurityPolicies.None
            ? requestedType == UserTokenType.UserName && endpoint.SecurityMode == MessageSecurityMode.SignAndEncrypt
            : UaSecurityPolicy.Find(uri) is { IsSupported: true };
    }

    /// <summary>
    /// 操作前固定调用方数组和发现证书链，不在每个广告项上重复校验配置。
    /// </summary>
    private static UaEndpointSelectionOptions Snapshot(UaEndpointSelectionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options.SecurityPolicies);
        ArgumentNullException.ThrowIfNull(options.SecurityModes);
        ArgumentNullException.ThrowIfNull(options.LocaleIds);
        ArgumentNullException.ThrowIfNull(options.TimeProvider);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.ApplicationUri);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.OperationTimeout, 1);
        if (options.SecurityPolicies.Length == 0 || Array.Exists(options.SecurityPolicies, string.IsNullOrWhiteSpace)
            || options.SecurityModes.Length == 0 || Array.Exists(options.SecurityModes,
                static mode => mode is not (MessageSecurityMode.None or MessageSecurityMode.Sign or MessageSecurityMode.SignAndEncrypt)))
            throw new ArgumentException("Endpoint selection requires non-empty policies and valid security modes.", nameof(options));
        if (options.UserTokenType is not (UserTokenType.Anonymous or UserTokenType.UserName or UserTokenType.Certificate))
            throw new ArgumentOutOfRangeException(nameof(options), "The requested user identity is not implemented.");
        if (options.ServerApplicationUri != null && string.IsNullOrWhiteSpace(options.ServerApplicationUri))
            throw new ArgumentException("The expected server application URI cannot be blank.", nameof(options));
        var security = options.DiscoverySecurity;
        return new UaEndpointSelectionOptions
        {
            SecurityPolicies = (string[])options.SecurityPolicies.Clone(),
            SecurityModes = (MessageSecurityMode[])options.SecurityModes.Clone(),
            UserTokenType = options.UserTokenType,
            AllowUnsecuredUserName = options.AllowUnsecuredUserName,
            AllowEncryptedUserName = options.AllowEncryptedUserName,
            ServerApplicationUri = options.ServerApplicationUri,
            UseDiscoveryHost = options.UseDiscoveryHost,
            LocaleIds = (string[])options.LocaleIds.Clone(),
            OperationTimeout = options.OperationTimeout,
            ApplicationUri = options.ApplicationUri,
            TimeProvider = options.TimeProvider,
            DiscoverySecurity = security == null ? null : new UaClientSecurityOptions
            {
                SecurityPolicyUri = security.SecurityPolicyUri,
                SecurityMode = security.SecurityMode,
                ApplicationCertificate = security.ApplicationCertificate,
                ApplicationCertificateChain = security.ApplicationCertificateChain.ToArray(),
                ServerCertificate = security.ServerCertificate.ToArray(),
                ServerApplicationUri = security.ServerApplicationUri,
                CertificateValidator = security.CertificateValidator
            }
        };
    }

    /// <summary>
    /// 调用方地址必须是已支持的绝对 TCP URL，非法地址在任何网络请求之前暴露。
    /// </summary>
    private static Uri ParseUrl(string address) => TryUrl(address, out var parsed) ? parsed!
        : throw new ArgumentException("Expected an opc.tcp endpoint with a port and no credentials, query or fragment.", nameof(address));

    /// <summary>
    /// 不可信广告使用相同地址合同，但无效项仅被跳过，不阻断其它有效广告。
    /// </summary>
    private static bool TryUrl(string? address, out Uri? parsed) => Uri.TryCreate(address, UriKind.Absolute, out parsed)
        && parsed.Scheme == "opc.tcp" && parsed.Port > 0 && string.IsNullOrEmpty(parsed.UserInfo)
        && string.IsNullOrEmpty(parsed.Query) && string.IsNullOrEmpty(parsed.Fragment);
}
