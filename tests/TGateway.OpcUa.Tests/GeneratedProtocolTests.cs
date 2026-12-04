using System;
using System.Buffers;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 通过真实编译与固定服务向量验证生成模型、编解码和注册，避免仅比较生成字符串。
/// </summary>
public sealed class GeneratedProtocolTests
{
    /// <summary>
    /// Read 请求字段顺序、标准类型编号和静态注册由独立协议向量共同校验。
    /// </summary>
    [Test]
    public void StandardServicesCompileAndUseCorrectEncodingIds()
    {
        var request = new ReadRequest
        {
            RequestHeader = new RequestHeader
            {
                RequestHandle = 7,
                TimeoutHint = 3000
            },
            TimestampsToReturn = TimestampsToReturn.Both,
            NodesToRead = new[]
            {
                new ReadValueId
                {
                    NodeId = new UaNodeId(1001, 2),
                    AttributeId = UaAttributeIds.Value
                }
            }
        };
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        writer.WriteNodeId(new UaNodeId(request.BinaryEncodingId));
        request.Encode(ref writer);
        const string expected = "01007702" + "0000" + "0000000000000000" + "07000000" + "00000000" +
            "FFFFFFFF" + "B80B0000" + "000000" + "0000000000000000" + "02000000" + "01000000" +
            "0102E903" + "0D000000" + "FFFFFFFF" + "0000FFFFFFFF";
        Assert.That(Convert.ToHexString(buffer.WrittenSpan), Is.EqualTo(expected));
        var reader = new UaBinaryReader(Convert.FromHexString(expected));
        var encoding = reader.ReadNodeId();
        var decoded = (ReadRequest)UaProtocolCodec.Decode(encoding.NumericIdentifier, ref reader)!;
        Assert.That(decoded.NodesToRead![0].NodeId, Is.EqualTo(new UaNodeId(1001, 2)));
        Assert.That(decoded.RequestHeader.RequestHandle, Is.EqualTo(7));
        Assert.That(UaServiceCatalog.ResponseEncodingId(631), Is.EqualTo(634));
        reader.EnsureEnd();
    }

    /// <summary>
    /// 继承结构的 Binary 正文必须先写基类 PolicyId，再写子类字段。
    /// </summary>
    [Test]
    public void DerivedIdentityTokenEncodesBaseFieldsFirst()
    {
        var token = new UserNameIdentityToken
        {
            PolicyId = "p",
            UserName = "u",
            Password = new byte[] { 7 },
            EncryptionAlgorithm = null
        };
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new UaBinaryWriter(buffer);
        token.Encode(ref writer);
        Assert.That(Convert.ToHexString(buffer.WrittenSpan), Is.EqualTo("010000007001000000750100000007FFFFFFFF"));
        var reader = new UaBinaryReader(buffer.WrittenSpan);
        var decoded = UaProtocolCodec.ReadUserNameIdentityToken(ref reader);
        Assert.That(decoded.PolicyId, Is.EqualTo("p"));
        Assert.That(decoded.Password, Is.EqualTo(new byte[] { 7 }));
        reader.EnsureEnd();
    }
}
