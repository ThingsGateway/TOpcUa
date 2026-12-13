using System;
using System.Collections.Generic;
using System.Security.Cryptography.X509Certificates;

using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>
/// 会话独占的ECC或RSA-DH用户身份，沿标准ECDH参数交付签名公钥，使用后轮换且不与通道共享。
/// </summary>
internal sealed class UaEphemeralSessionKey : IDisposable
{
    /// <summary>
    /// 标准请求参数名仅在命名空间零解释，不把同名厂商字段作为协议控制。
    /// </summary>
    internal const string PolicyParameter = "ECDHPolicyUri";

    /// <summary>
    /// 标准响应参数承载签名后的EphemeralKeyType或明确失败状态。
    /// </summary>
    internal const string KeyParameter = "ECDHKey";

    /// <summary>
    /// 当前会话临时私钥只在解密期间借用，关闭或替换时释放。
    /// </summary>
    internal UaEphemeralKeyExchange Exchange { get; }

    /// <summary>
    /// 用户封装固定使用请求选定的完整协商及摘要计划。
    /// </summary>
    internal UaEphemeralSecurityPolicy Policy { get; }

    /// <summary>
    /// 公共响应只保存公钥和签名，编码后调用方不持有本实例私钥。
    /// </summary>
    private readonly EphemeralKeyType _response;

    /// <summary>
    /// 已替换但尚未交付的公钥，在策略请求被拒绝后由下一次无策略请求的激活返回。
    /// </summary>
    private bool _pending;

    /// <summary>
    /// 建立会话专用临时交换，再用当前策略的应用私钥签公钥，部分失败释放协商私钥。
    /// </summary>
    private UaEphemeralSessionKey(UaEphemeralSecurityPolicy policy, X509Certificate2 certificate)
    {
        Policy = policy;
        Exchange = policy.CreateExchange();
        try
        {
            using var key = policy.OpenSignatureKey(certificate, true);
            var signature = new byte[policy.SignatureSize(key)];
            if (!policy.TrySignData(key, Exchange.PublicKey.Span, signature, out var written) || written != signature.Length)
                throw new UaException(UaStatusCodes.BadSecurityChecksFailed, "The signing provider returned an incomplete ephemeral key signature.");
            _response = new EphemeralKeyType
            {
                PublicKey = Exchange.PublicKey.ToArray(),
                Signature = signature
            };
        }
        catch
        {
            Exchange.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 客户端请求用户封装策略，不把请求放到通道nonce或用户令牌自定义字段中。
    /// </summary>
    internal static UaExtensionObject Request(string uri)
        => UaMessageEncoding.EncodeExtension(new AdditionalParametersType
        {
            Parameters = new[]
        {
            new Protocol.KeyValuePair { Key = new UaQualifiedName(0, PolicyParameter), Value = new UaVariant(UaBuiltInType.String, uri) }
        }
        });

    /// <summary>
    /// 从已认证响应中取得唯一签名公钥；错误状态、重复参数或错误Variant不能被当成空值降级。
    /// </summary>
    internal static byte[] ReadResponse(UaExtensionObject header, UaEphemeralSecurityPolicy policy, X509Certificate2 certificate)
    {
        var parameters = UaMessageEncoding.DecodeExtension(header) as AdditionalParametersType;
        EphemeralKeyType? result = null;
        foreach (var parameter in parameters?.Parameters ?? Array.Empty<Protocol.KeyValuePair>())
        {
            if (parameter.Key != new UaQualifiedName(0, KeyParameter))
                continue;
            if (result != null || parameter.Value.Type != UaBuiltInType.ExtensionObject || parameter.Value.IsArray
                || parameter.Value.Value is not UaExtensionObject extension
                || UaMessageEncoding.DecodeExtension(extension) is not EphemeralKeyType key)
                throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The server did not return a unique valid ephemeral key.");
            result = key;
        }
        if (result?.PublicKey == null || result.Signature == null)
            throw new UaException(UaStatusCodes.BadIdentityTokenInvalid, "The server did not provide the requested ephemeral key.");
        policy.ValidateChannelNonce(result.PublicKey);
        using var verifier = policy.OpenSignatureKey(certificate, false);
        if (!policy.VerifyData(verifier, result.PublicKey, result.Signature))
            throw new UaException(UaStatusCodes.BadSecurityChecksFailed, "The server ephemeral key signature is invalid.");
        return result.PublicKey;
    }

    /// <summary>
    /// 完整编码响应后才提交临时身份；已使用的私钥即使遇到策略拒绝也必须替换并保留待交付公钥。
    /// </summary>
    internal static UaExtensionObject Process(UaExtensionObject header, UaApplicationIdentity identity,
        ref UaEphemeralSessionKey? current, bool creating, bool used)
    {
        var parameters = UaMessageEncoding.DecodeExtension(header) as AdditionalParametersType;
        var response = new List<Protocol.KeyValuePair>();
        var requested = false;
        UaEphemeralSessionKey? candidate = null;
        var delivered = false;
        try
        {
            foreach (var parameter in parameters?.Parameters ?? Array.Empty<Protocol.KeyValuePair>())
            {
                if (parameter.Key != new UaQualifiedName(0, PolicyParameter))
                {
                    if (creating)
                        response.Add(parameter);
                    continue;
                }
                if (requested)
                    continue;
                if (parameter.Value.Type != UaBuiltInType.String || parameter.Value.IsArray || parameter.Value.Value is not string uri)
                {
                    if (creating)
                        response.Add(parameter);
                    continue;
                }
                requested = true;
                var policy = UaSecurityPolicy.Find(uri) as UaEphemeralSecurityPolicy;
                if (policy == null || !policy.IsSupported || !TryCreate(policy, identity.Certificate, out candidate))
                {
                    response.Add(new Protocol.KeyValuePair
                    {
                        Key = new UaQualifiedName(0, KeyParameter),
                        Value = new UaVariant(UaBuiltInType.StatusCode, UaStatusCodes.BadSecurityPolicyRejected)
                    });
                    continue;
                }
                response.Add(candidate!.Parameter());
                delivered = true;
            }
            if (candidate == null && used && current != null)
                candidate = new UaEphemeralSessionKey(current.Policy, identity.Certificate);
            if (!requested && (candidate != null || current?._pending == true))
            {
                response.Add((candidate ?? current)!.Parameter());
                delivered = true;
            }
            var encoded = response.Count == 0 ? default : UaMessageEncoding.EncodeExtension(new AdditionalParametersType { Parameters = response.ToArray() });
            if (candidate != null)
            {
                current?.Dispose();
                current = candidate;
                candidate = null;
                current._pending = !delivered;
            }
            else if (delivered && current != null)
                current._pending = false;
            return encoded;
        }
        finally
        {
            candidate?.Dispose();
        }
    }

    /// <summary>
    /// 已注册但不匹配应用证书的用户策略按不支持回应，不影响原有会话或临时身份。
    /// </summary>
    private static bool TryCreate(UaEphemeralSecurityPolicy policy, X509Certificate2 certificate, out UaEphemeralSessionKey? result)
    {
        try
        {
            result = new UaEphemeralSessionKey(policy, certificate);
            return true;
        }
        catch (UaException exception) when (exception.StatusCode is UaStatusCodes.BadCertificateUseNotAllowed or UaStatusCodes.BadSecurityPolicyRejected
            or UaStatusCodes.BadCertificateInvalid)
        {
            result = null;
            return false;
        }
    }

    /// <summary>
    /// 生成签名公钥的独立线上扩展对象，后续私钥释放不影响已经构造的响应。
    /// </summary>
    private Protocol.KeyValuePair Parameter() => new()
    {
        Key = new UaQualifiedName(0, KeyParameter),
        Value = new UaVariant(UaBuiltInType.ExtensionObject, UaMessageEncoding.EncodeExtension(_response))
    };

    /// <summary>
    /// 释放密钥交换对象持有的私钥。已编码的公钥和签名由响应持有。
    /// </summary>
    public void Dispose() => Exchange.Dispose();
}
