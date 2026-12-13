using System;
using System.Collections.Generic;
using System.Text;

using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>已经深复制和完整验证的角色映射，读取与匹配不修改正文，也不持有目录写锁。</summary>
internal sealed class UaRoleSnapshot
{
    /// <summary>严格UTF8用于提前拒绝非法代理项，所有字符串在复制复杂正文前受相同字节预算限制。</summary>
    private static readonly UTF8Encoding Utf8 = new(false, true);
    /// <summary>仅该快照持有的完整协议配置，对外返回时再次深复制。</summary>
    internal UaRoleConfiguration Configuration { get; }
    /// <summary>目录提交预先累计的真实条目数，低频修改不扫描旧角色的每个条目。</summary>
    internal int MappingCount { get; }
    /// <summary>只编码一次的身份正文，属性响应复制字节而不反复序列化每条规则。</summary>
    private readonly UaExtensionObject[] _identities;
    /// <summary>端点属性与身份属性采用同样的独占响应所有权。</summary>
    private readonly UaExtensionObject[] _endpoints;

    /// <summary>先限制数量与文本，再逐项验证重复和形状；失败时不会产生可发布的部分配置。</summary>
    internal UaRoleSnapshot(UaRoleConfiguration configuration, UaRoleOptions options)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (configuration.Identities == null || configuration.Applications == null || configuration.Endpoints == null)
            throw Invalid("Role mapping arrays cannot be null.");
        var count = (long)configuration.Identities.Length + configuration.Applications.Length + configuration.Endpoints.Length;
        if (count > options.MaximumMappings) throw new UaException(UaStatusCodes.BadResourceUnavailable, "The role mapping budget has been reached.");
        var identities = new IdentityMappingRuleType[configuration.Identities.Length];
        var seen = new HashSet<(IdentityCriteriaType, string)>();
        for (var index = 0; index < identities.Length; index++)
        {
            var rule = Rule(configuration.Identities[index], options);
            if (!seen.Add((rule.CriteriaType, rule.Criteria!))) throw new UaException(UaStatusCodes.BadAlreadyExists, "Equivalent identity rules are not allowed.");
            identities[index] = rule;
        }
        var applications = configuration.Applications.AsSpan().ToArray(); var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var application in applications)
        {
            Text(application, options, false); AbsoluteUri(application);
            if (!names.Add(application)) throw new UaException(UaStatusCodes.BadAlreadyExists, "The application mapping already exists.");
        }
        var endpoints = new EndpointType[configuration.Endpoints.Length];
        for (var index = 0; index < endpoints.Length; index++)
        {
            var endpoint = Endpoint(configuration.Endpoints[index], options);
            for (var previous = 0; previous < index; previous++)
                if (Equivalent(endpoint, endpoints[previous])) throw new UaException(UaStatusCodes.BadAlreadyExists, "The endpoint mapping already exists.");
            endpoints[index] = endpoint;
        }
        Configuration = configuration with { Identities = identities, Applications = applications, Endpoints = endpoints };
        MappingCount = (int)count;
        _identities = Array.ConvertAll(identities, static rule => UaMessageEncoding.EncodeExtension(rule));
        _endpoints = Array.ConvertAll(endpoints, static endpoint => UaMessageEncoding.EncodeExtension(endpoint));
    }

    /// <summary>宿主和客户端取得独立协议对象，修改返回值不能改变有效授权配置。</summary>
    internal UaRoleConfiguration Copy() => Configuration with
    {
        Identities = Array.ConvertAll(Configuration.Identities, static rule => new IdentityMappingRuleType { CriteriaType = rule.CriteriaType, Criteria = rule.Criteria }),
        Applications = Configuration.Applications.AsSpan().ToArray(),
        Endpoints = Array.ConvertAll(Configuration.Endpoints, static endpoint => Clone(endpoint))
    };

    /// <summary>动态属性保留准确线存储，布尔标量无装箱，复杂正文由响应独占。</summary>
    internal UaVariant Read(string name) => name switch
    {
        "Identities" => UaValueOperations.Clone(new UaVariant(UaBuiltInType.ExtensionObject, _identities, true)),
        "ApplicationsExclude" => UaVariant.FromBoolean(Configuration.ApplicationsExclude),
        "Applications" => new(UaBuiltInType.String, Configuration.Applications.AsSpan().ToArray(), true),
        "EndpointsExclude" => UaVariant.FromBoolean(Configuration.EndpointsExclude),
        "Endpoints" => UaValueOperations.Clone(new UaVariant(UaBuiltInType.ExtensionObject, _endpoints, true)),
        "CustomConfiguration" => UaVariant.FromBoolean(Configuration.CustomConfiguration),
        _ => throw new UaException(UaStatusCodes.BadAttributeIdInvalid, "The role field is unknown.")
    };

    /// <summary>先应用真实应用及端点限制，再合并标准身份与宿主显式裁决；空标准配置不会自行授予角色。</summary>
    internal bool Matches(UaAuthenticatedUser user, UaRoleSessionIdentity? identity, UaRoleClaims? claims, Func<UaAuthenticatedUser, UaNodeId, bool>? custom, UaNodeId roleId)
    {
        if (Configuration.Applications.Length != 0)
        {
            if (identity?.TrustedApplication != true) return false;
            var contained = Array.IndexOf(Configuration.Applications, identity.ApplicationUri) >= 0;
            if (contained == Configuration.ApplicationsExclude) return false;
        }
        if (Configuration.Endpoints.Length != 0)
        {
            if (identity == null) return false;
            var contained = false;
            foreach (var endpoint in Configuration.Endpoints) if (Matches(endpoint, identity.Endpoint)) { contained = true; break; }
            if (contained == Configuration.EndpointsExclude) return false;
        }
        foreach (var rule in Configuration.Identities)
            if (Matches(rule, user, identity, claims)) return true;
        return Configuration.CustomConfiguration && custom?.Invoke(user, roleId) == true;
    }

    /// <summary>九种标准条件分别匹配用户、应用和可信claims，不把用户名猜成证书或应用身份。</summary>
    private static bool Matches(IdentityMappingRuleType rule, UaAuthenticatedUser user, UaRoleSessionIdentity? identity, UaRoleClaims? claims)
        => rule.CriteriaType switch
        {
            IdentityCriteriaType.Anonymous => user.TokenType == UserTokenType.Anonymous,
            IdentityCriteriaType.AuthenticatedUser => user.TokenType != UserTokenType.Anonymous,
            IdentityCriteriaType.UserName => user.TokenType == UserTokenType.UserName && user.Subject == rule.Criteria,
            IdentityCriteriaType.Thumbprint => user.TokenType == UserTokenType.Certificate && identity != null && Array.IndexOf(identity.Thumbprints, rule.Criteria) >= 0,
            IdentityCriteriaType.X509Subject => user.TokenType == UserTokenType.Certificate && identity != null && Array.IndexOf(identity.Subjects, rule.Criteria) >= 0,
            IdentityCriteriaType.Application => user.TokenType == UserTokenType.Anonymous && identity?.TrustedApplication == true && identity.ApplicationUri == rule.Criteria,
            IdentityCriteriaType.TrustedApplication => identity?.TrustedApplication == true,
            IdentityCriteriaType.GroupId => claims != null && Contains(claims.Groups.Span, rule.Criteria!),
            IdentityCriteriaType.Role => claims != null && ClaimRole(claims, rule.Criteria!),
            _ => false
        };

    /// <summary>带iss前缀的规则要求完整签发者和角色同时匹配，未限定规则只检查原始角色名称。</summary>
    private static bool ClaimRole(UaRoleClaims claims, string criteria)
    {
        var separator = criteria.LastIndexOf('/');
        return separator < 0 ? Contains(claims.Roles.Span, criteria)
            : separator > 0 && separator < criteria.Length - 1 && claims.Issuer.AsSpan().SequenceEqual(criteria.AsSpan(0, separator))
                && Contains(claims.Roles.Span, criteria.AsSpan(separator + 1));
    }

    /// <summary>claims按大小写敏感的文本匹配，不在授权热点分配子串或临时集合。</summary>
    private static bool Contains(ReadOnlySpan<string> values, ReadOnlySpan<char> expected)
    {
        foreach (var value in values) if (value.AsSpan().SequenceEqual(expected)) return true;
        return false;
    }

    /// <summary>端点规则中的空文本和Invalid模式为通配，候选始终是真实通道端点。</summary>
    private static bool Matches(EndpointType rule, EndpointType candidate)
        => (string.IsNullOrEmpty(rule.EndpointUrl) || rule.EndpointUrl == candidate.EndpointUrl)
            && (rule.SecurityMode == MessageSecurityMode.Invalid || rule.SecurityMode == candidate.SecurityMode)
            && (string.IsNullOrEmpty(rule.SecurityPolicyUri) || rule.SecurityPolicyUri == candidate.SecurityPolicyUri)
            && (string.IsNullOrEmpty(rule.TransportProfileUri) || rule.TransportProfileUri == candidate.TransportProfileUri);

    /// <summary>存储等价严格比较所有字段，不能用端点匹配的通配规则判断重复。</summary>
    internal static bool Equivalent(EndpointType left, EndpointType right)
        => (left.EndpointUrl ?? string.Empty) == (right.EndpointUrl ?? string.Empty) && left.SecurityMode == right.SecurityMode
            && (left.SecurityPolicyUri ?? string.Empty) == (right.SecurityPolicyUri ?? string.Empty)
            && (left.TransportProfileUri ?? string.Empty) == (right.TransportProfileUri ?? string.Empty);

    /// <summary>标准忽略条件中的null与空字符串等价，其余文本保持精确匹配。</summary>
    internal static bool Equivalent(IdentityMappingRuleType left, IdentityMappingRuleType right)
        => left.CriteriaType == right.CriteriaType && (left.Criteria ?? string.Empty) == (right.Criteria ?? string.Empty);

    /// <summary>只复制已知四字段，不将宿主可变EndpointType存入当前目录。</summary>
    internal static EndpointType Clone(EndpointType endpoint) => new()
    {
        EndpointUrl = endpoint.EndpointUrl,
        SecurityMode = endpoint.SecurityMode,
        SecurityPolicyUri = endpoint.SecurityPolicyUri,
        TransportProfileUri = endpoint.TransportProfileUri
    };

    /// <summary>规则验证在增删两边共用，移除无效输入不能误删空条件或其它身份类型。</summary>
    internal static IdentityMappingRuleType Rule(IdentityMappingRuleType? rule, UaRoleOptions options)
    {
        if (rule == null) throw Invalid("An identity mapping rule cannot be null.");
        var criteria = rule.Criteria ?? string.Empty; Text(criteria, options, true);
        var valid = rule.CriteriaType switch
        {
            IdentityCriteriaType.Anonymous or IdentityCriteriaType.AuthenticatedUser or IdentityCriteriaType.TrustedApplication => criteria.Length == 0,
            IdentityCriteriaType.UserName or IdentityCriteriaType.Role or IdentityCriteriaType.GroupId => criteria.Length != 0,
            IdentityCriteriaType.Application => Uri.TryCreate(criteria, UriKind.Absolute, out _),
            IdentityCriteriaType.Thumbprint => Hex(criteria),
            IdentityCriteriaType.X509Subject => Subject(criteria),
            _ => false
        };
        if (!valid) throw Invalid("The identity mapping criterion is invalid.");
        return new() { CriteriaType = rule.CriteriaType, Criteria = criteria };
    }

    /// <summary>端点至少约束一个字段，未知安全模式及无效URI不能成为永远匹配或永远失效的成功配置。</summary>
    internal static EndpointType Endpoint(EndpointType? endpoint, UaRoleOptions options)
    {
        if (endpoint == null) throw Invalid("An endpoint mapping cannot be null.");
        Text(endpoint.EndpointUrl, options, true); Text(endpoint.SecurityPolicyUri, options, true); Text(endpoint.TransportProfileUri, options, true);
        if (endpoint.SecurityMode is not (MessageSecurityMode.Invalid or MessageSecurityMode.None or MessageSecurityMode.Sign or MessageSecurityMode.SignAndEncrypt)
            || string.IsNullOrEmpty(endpoint.EndpointUrl) && string.IsNullOrEmpty(endpoint.SecurityPolicyUri)
                && string.IsNullOrEmpty(endpoint.TransportProfileUri) && endpoint.SecurityMode == MessageSecurityMode.Invalid)
            throw Invalid("An endpoint mapping must contain a valid non-default field.");
        foreach (var value in new[] { endpoint.EndpointUrl, endpoint.SecurityPolicyUri, endpoint.TransportProfileUri })
            if (!string.IsNullOrEmpty(value)) AbsoluteUri(value);
        return Clone(endpoint);
    }

    /// <summary>公开和协议文本采用同一严格UTF8预算，拒绝控制字符及无效Unicode。</summary>
    internal static void Text(string? value, UaRoleOptions options, bool empty)
    {
        if (value == null) { if (empty) return; throw Invalid("A role mapping text cannot be null."); }
        if (!empty && string.IsNullOrWhiteSpace(value)) throw Invalid("A role mapping text cannot be empty.");
        try
        {
            if (value.Length > options.MaximumTextBytes || Utf8.GetByteCount(value) > options.MaximumTextBytes)
                throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "A role mapping text exceeds its UTF8 budget.");
        }
        catch (EncoderFallbackException exception) { throw new UaException(UaStatusCodes.BadInvalidArgument, "A role mapping text contains invalid Unicode.", exception); }
        foreach (var character in value) if (char.IsControl(character)) throw Invalid("A role mapping text contains control characters.");
    }

    /// <summary>应用及端点URI必须是完整绝对身份，不在授权时解析或归一化其大小写。</summary>
    private static void AbsoluteUri(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out _)) throw Invalid("A role mapping URI must be absolute.");
    }

    /// <summary>证书指纹使用完整偶数字节大写十六进制，空文本及分隔符均拒绝。</summary>
    private static bool Hex(string value)
    {
        if (value.Length == 0 || value.Length % 2 != 0) return false;
        foreach (var character in value) if (!(character is >= '0' and <= '9' or >= 'A' and <= 'F')) return false;
        return true;
    }

    /// <summary>主体条件严格消费Name="Value"序列，未知字段、引号尾随和截断均不能部分匹配。</summary>
    private static bool Subject(string value)
    {
        if (value.Length == 0) return false;
        var remaining = value.AsSpan();
        while (!remaining.IsEmpty)
        {
            var equals = remaining.IndexOf('='); if (equals < 1) return false;
            var name = remaining[..equals];
            if (!(name is "CN" or "O" or "OU" or "DC" or "L" or "S" or "C" or "dnQualifier" or "serialNumber")) return false;
            remaining = remaining[(equals + 1)..]; if (remaining.IsEmpty || remaining[0] != '"') return false;
            remaining = remaining[1..]; var quote = remaining.IndexOf('"'); if (quote < 0) return false;
            remaining = remaining[(quote + 1)..]; if (remaining.IsEmpty) return true;
            if (remaining[0] != '/' || remaining.Length == 1) return false;
            remaining = remaining[1..];
        }
        return false;
    }

    /// <summary>标准参数错误保持可供协议调用者观察的准确状态。</summary>
    private static UaException Invalid(string message) => new(UaStatusCodes.BadInvalidArgument, message);
}
