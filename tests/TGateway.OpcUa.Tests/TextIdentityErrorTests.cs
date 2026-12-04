using System;
using System.Text;

using NUnit.Framework;

namespace TGateway.OpcUa.Tests;

/// <summary>从公开文本解码入口验证错误身份统一为协议状态，且保留上下文配额的准确错误。</summary>
public sealed class TextIdentityErrorTests
{
    /// <summary>固定目录使非法本地索引和远程身份区别明确，不隐式添加命名空间。</summary>
    private static readonly UaTextEncodingContext Context = new(new[] { UaBinarySchema.UaNamespaceUri, "urn:identity-errors" });

    /// <summary>数值溢出、非法 GUID、Base64 和空数字都必须是 BadDecodingError，不能泄漏 CLR 解析异常。</summary>
    [TestCase("json", false, "i=4294967296", TestName = "JsonNodeOverflow")]
    [TestCase("json", true, "i=4294967296", TestName = "JsonExpandedOverflow")]
    [TestCase("xml", false, "i=4294967296", TestName = "XmlNodeOverflow")]
    [TestCase("xml", true, "i=4294967296", TestName = "XmlExpandedOverflow")]
    [TestCase("json", false, "g=invalid", TestName = "JsonNodeMalformedGuid")]
    [TestCase("json", true, "g=invalid", TestName = "JsonExpandedMalformedGuid")]
    [TestCase("xml", false, "g=invalid", TestName = "XmlNodeMalformedGuid")]
    [TestCase("xml", true, "g=invalid", TestName = "XmlExpandedMalformedGuid")]
    [TestCase("json", false, "b=?", TestName = "JsonNodeMalformedBase64")]
    [TestCase("json", true, "b=?", TestName = "JsonExpandedMalformedBase64")]
    [TestCase("xml", false, "b=?", TestName = "XmlNodeMalformedBase64")]
    [TestCase("xml", true, "b=?", TestName = "XmlExpandedMalformedBase64")]
    [TestCase("json", false, "i=", TestName = "JsonNodeMissingNumber")]
    [TestCase("json", true, "i=", TestName = "JsonExpandedMissingNumber")]
    [TestCase("xml", false, "i=", TestName = "XmlNodeMissingNumber")]
    [TestCase("xml", true, "i=", TestName = "XmlExpandedMissingNumber")]
    public void MalformedIdentityIsAProtocolDecodingError(string format, bool expanded, string identifier)
    {
        var text = (expanded ? "svr=1;" : "") + "ns=1;" + identifier;
        var exception = Assert.Throws<UaException>(() => Decode(format, expanded, text));
        Assert.That(exception!.StatusCode, Is.EqualTo(UaStatusCodes.BadDecodingError));
    }

    /// <summary>文本配额超限仍保留 BadEncodingLimitsExceeded，不被宽泛解析异常处理改写。</summary>
    [TestCase("json", false)]
    [TestCase("json", true)]
    [TestCase("xml", false)]
    [TestCase("xml", true)]
    public void ContextQuotaRetainsItsSpecificStatus(string format, bool expanded)
    {
        var limits = new UaEncodingLimits(maxMessageLength: 256, maxByteStringLength: 64);
        var context = new UaTextEncodingContext(Context.NamespaceUris, limits: limits);
        var exception = Assert.Throws<UaException>(() => Decode(format, expanded, "ns=1;s=" + new string('中', 32), context));
        Assert.That(exception!.StatusCode, Is.EqualTo(UaStatusCodes.BadEncodingLimitsExceeded));
    }

    /// <summary>从手写线上正文进入公开 Variant 解码，覆盖生成值分派调用的真实身份读取器。</summary>
    private static void Decode(string format, bool expanded, string text, UaTextEncodingContext? context = null)
    {
        if (format == "json")
        {
            var type = expanded ? UaBuiltInType.ExpandedNodeId : UaBuiltInType.NodeId;
            var input = Encoding.UTF8.GetBytes("{\"UaType\":" + (byte)type + ",\"Value\":\"" + text + "\"}");
            UaJsonEncoding.DecodeVariant(input, context ?? Context);
        }
        else
        {
            var name = expanded ? "ExpandedNodeId" : "NodeId";
            var input = Encoding.UTF8.GetBytes("<Variant xmlns=\"" + UaXmlNames.TypesNamespace + "\"><Value><" + name
                + "><Identifier>" + text + "</Identifier></" + name + "></Value></Variant>");
            UaXmlEncoding.DecodeVariant(input, context ?? Context);
        }
    }
}
