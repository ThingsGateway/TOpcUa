using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 在真实协议分派上验证声明类型、品质和时标写权限，拒绝请求不能修改当前值。
/// </summary>
public sealed class ValueContractTransportTests
{
    /// <summary>
    /// 标准变量缺省只开放值写入，品质、源时标和服务时标各自执行独立的协议约束。
    /// </summary>
    [Test]
    public async Task StatusAndTimestampPermissionsPreserveRejectedValuesAndAllowRecovery()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = new UaServer();
        var ordinary = Install(server, "ordinary", UaNodeIds.Int32, UaVariant.FromInt32(1));
        var extended = Install(server, "extended", UaNodeIds.Int32, UaVariant.FromInt32(2),
            AccessLevelType.StatusWrite | AccessLevelType.TimestampWrite);
        var restricted = Install(server, "restricted", UaNodeIds.Int32, UaVariant.FromInt32(3),
            AccessLevelType.StatusWrite | AccessLevelType.TimestampWrite, AccessLevelType.CurrentRead | AccessLevelType.CurrentWrite);
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var source = DateTime.UnixEpoch.AddDays(2);
        var result = await client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[]
        {
            Write(ordinary, new UaDataValue(UaVariant.FromInt32(10), UaStatusCodes.Bad)),
            Write(ordinary, new UaDataValue(UaVariant.FromInt32(11), UaStatusCodes.GoodClamped)),
            Write(ordinary, new UaDataValue(UaVariant.FromInt32(12), SourceTimestamp: source)),
            Write(extended, new UaDataValue(UaVariant.FromInt32(20), ServerTimestamp: source)),
            Write(restricted, new UaDataValue(UaVariant.FromInt32(30), UaStatusCodes.Bad)),
            Write(restricted, new UaDataValue(UaVariant.FromInt32(31), SourceTimestamp: source))
        }
        }, timeout.Token);
        Assert.That(result.Results, Is.EqualTo(new[]
        {
            UaStatusCodes.BadWriteNotSupported, UaStatusCodes.BadWriteNotSupported, UaStatusCodes.BadWriteNotSupported,
            UaStatusCodes.BadWriteNotSupported, UaStatusCodes.BadUserAccessDenied, UaStatusCodes.BadUserAccessDenied
        }));
        var read = await client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Both,
            NodesToRead = new[] { Read(ordinary), Read(extended), Read(restricted) }
        }, timeout.Token);
        Assert.That(read.Results!.Select(value => value.Value!.Value.GetInt32()), Is.EqualTo(new[] { 1, 2, 3 }));
        Assert.That(read.Results!.Select(value => value.StatusCode), Is.All.EqualTo(UaStatusCodes.Good));
        Assert.That(read.Results!.Select(value => value.SourceTimestamp), Is.All.Null);
        var goodWithInformation = UaStatusCodes.Good | UaStatusCodeMasks.DataValueInfoType;
        result = await client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[]
        {
            Write(ordinary, new UaDataValue(UaVariant.FromInt32(40), goodWithInformation)),
            Write(extended, new UaDataValue(UaVariant.FromInt32(50), UaStatusCodes.Bad, source, SourcePicoseconds: 17)),
            Write(restricted, new UaDataValue(UaVariant.FromInt32(60)))
        }
        }, timeout.Token);
        Assert.That(result.Results, Is.All.EqualTo(UaStatusCodes.Good));
        read = await client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Both,
            NodesToRead = new[] { Read(ordinary), Read(extended), Read(restricted) }
        }, timeout.Token);
        Assert.That(read.Results![0].StatusCode, Is.EqualTo(goodWithInformation));
        Assert.That(read.Results[0].Value!.Value.GetInt32(), Is.EqualTo(40));
        Assert.That(read.Results[1].StatusCode, Is.EqualTo(UaStatusCodes.Bad));
        Assert.That(read.Results[1].SourceTimestamp, Is.EqualTo(source));
        Assert.That(read.Results[1].SourcePicoseconds, Is.EqualTo(17));
        Assert.That(read.Results[2].Value!.Value.GetInt32(), Is.EqualTo(60));
    }

    /// <summary>
    /// 抽象类型依据声明接受不同数值标签和形状，可空标量可写空值，具体类型拒绝旁系标签。
    /// </summary>
    [Test]
    public async Task WritesUseDeclaredTypesAndRanksInsteadOfThePreviouslyStoredTag()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = new UaServer();
        var number = Install(server, "number", UaNodeIds.Number, UaVariant.FromInt32(1));
        var any = Install(server, "any", UaNodeIds.BaseDataType, UaVariant.FromInt32(2), rank: UaValueRanks.Any);
        var text = Install(server, "text", UaNodeIds.String, new UaVariant(UaBuiltInType.String, "initial"));
        var concrete = Install(server, "concrete", UaNodeIds.Int32, UaVariant.FromInt32(3));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var result = await client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[]
        {
            Write(number, new UaDataValue(UaVariant.FromDouble(2.5))),
            Write(any, new UaDataValue(new UaVariant(UaBuiltInType.UInt64, new[] { ulong.MaxValue }, true))),
            Write(text, new UaDataValue(default(UaVariant))),
            Write(concrete, new UaDataValue(new UaVariant(UaBuiltInType.String, "invalid")))
        }
        }, timeout.Token);
        Assert.That(result.Results, Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.Good, UaStatusCodes.Good, UaStatusCodes.BadTypeMismatch }));
        var read = await client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { Read(number), Read(any), Read(text), Read(concrete) }
        }, timeout.Token);
        Assert.That(read.Results![0].Value!.Value.GetDouble(), Is.EqualTo(2.5));
        Assert.That(read.Results[1].Value!.Value.Value, Is.EqualTo(new[] { ulong.MaxValue }));
        Assert.That(read.Results[2].Value!.Value.Type, Is.EqualTo(UaBuiltInType.Null));
        Assert.That(read.Results[3].Value!.Value.GetInt32(), Is.EqualTo(3));
        result = await client.WriteAsync(new WriteRequest
        {
            NodesToWrite = new[]
        {
            Write(any, new UaDataValue(new UaVariant(UaBuiltInType.String, "scalar"))),
            Write(text, new UaDataValue(new UaVariant(UaBuiltInType.String, "restored"))),
            Write(number, new UaDataValue(new UaVariant(UaBuiltInType.String, "invalid")))
        }
        }, timeout.Token);
        Assert.That(result.Results, Is.EqualTo(new[] { UaStatusCodes.Good, UaStatusCodes.Good, UaStatusCodes.BadTypeMismatch }));
        read = await client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { Read(number), Read(any), Read(text) }
        }, timeout.Token);
        Assert.That(read.Results![0].Value!.Value.GetDouble(), Is.EqualTo(2.5));
        Assert.That(read.Results[1].Value!.Value.Value, Is.EqualTo("scalar"));
        Assert.That(read.Results[2].Value!.Value.Value, Is.EqualTo("restored"));
    }

    /// <summary>
    /// 结构数组的范围写不能借用同一 ExtensionObject 标签绕过实际数据类型；编码选择只转换适用的值。
    /// </summary>
    [Test]
    public async Task StructuredRangeWritesAndBinaryEncodingPreserveExactTypeIdentity()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = new UaServer();
        var first = UaMessageEncoding.EncodeExtension(new Argument { Name = "first", DataType = UaNodeIds.Int32, ValueRank = UaValueRanks.Scalar });
        var second = UaMessageEncoding.EncodeExtension(new Argument { Name = "second", DataType = UaNodeIds.String, ValueRank = UaValueRanks.Scalar });
        var wrong = UaMessageEncoding.EncodeExtension(new LiteralOperand { Value = UaVariant.FromInt32(7) });
        var structured = Install(server, "structured", UaNodeIds.Argument,
            new UaVariant(UaBuiltInType.ExtensionObject, new[] { first, first }, true), rank: UaValueRanks.OneDimension);
        var scalar = Install(server, "scalar", UaNodeIds.Int32, UaVariant.FromInt32(5));
        var endpoint = SecurityHandshakeFixture.AllocateEndpoint();
        await server.StartAsync(endpoint, timeout.Token);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        await client.OpenSessionAsync(timeout.Token);
        var rejected = Write(structured, new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, new[] { wrong }, true)));
        rejected.IndexRange = "1";
        var accepted = Write(structured, new UaDataValue(new UaVariant(UaBuiltInType.ExtensionObject, new[] { second }, true)));
        accepted.IndexRange = "0";
        var result = await client.WriteAsync(new WriteRequest { NodesToWrite = new[] { rejected, accepted } }, timeout.Token);
        Assert.That(result.Results, Is.EqualTo(new[] { UaStatusCodes.BadTypeMismatch, UaStatusCodes.Good }));
        var read = await client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[]
        {
            new ReadValueId { NodeId = structured, AttributeId = UaAttributeIds.Value, DataEncoding = new UaQualifiedName(0, "Default Binary") },
            new ReadValueId { NodeId = structured, AttributeId = UaAttributeIds.Value, DataEncoding = new UaQualifiedName(1, "Default Binary") },
            new ReadValueId { NodeId = structured, AttributeId = UaAttributeIds.Value, DataEncoding = new UaQualifiedName(0, "Unknown") },
            new ReadValueId { NodeId = scalar, AttributeId = UaAttributeIds.Value, DataEncoding = new UaQualifiedName(0, "Default Binary") },
            new ReadValueId { NodeId = structured, AttributeId = UaAttributeIds.DataType, DataEncoding = new UaQualifiedName(0, "Default Binary") }
        }
        }, timeout.Token);
        Assert.That(read.Results!.Select(value => value.StatusCode), Is.EqualTo(new[]
        {
            UaStatusCodes.Good, UaStatusCodes.BadDataEncodingUnsupported, UaStatusCodes.BadDataEncodingInvalid,
            UaStatusCodes.BadDataEncodingUnsupported, UaStatusCodes.BadDataEncodingInvalid
        }));
        var stored = (UaExtensionObject[])read.Results![0].Value!.Value.Value!;
        Assert.That(stored, Has.Length.EqualTo(2));
        Assert.That(((Argument)UaMessageEncoding.DecodeExtension(stored[0])!).Name, Is.EqualTo("second"));
        Assert.That(((Argument)UaMessageEncoding.DecodeExtension(stored[1])!).Name, Is.EqualTo("first"));
        Assert.That(stored.All(value => value.EncodingId == UaNodeIds.ArgumentEncodingDefaultBinary), Is.True);
    }

    /// <summary>
    /// 测试变量使用字符串身份和固定声明，额外写能力与当前用户能力分别配置。
    /// </summary>
    private static UaNodeId Install(UaServer server, string name, UaNodeId type, UaVariant initial,
        AccessLevelType extra = default, AccessLevelType? user = null, int rank = UaValueRanks.Scalar)
    {
        var id = new UaNodeId(name, 1);
        server.AddressSpace.AddNode(new UaNode(id, NodeClass.Variable, new UaQualifiedName(1, name), new UaLocalizedText(name),
            type, new UaDataValue(initial), true, rank, options: new UaNodeOptions
            {
                AccessLevel = AccessLevelType.CurrentRead | AccessLevelType.CurrentWrite | extra,
                UserAccessLevel = user
            }));
        return id;
    }

    /// <summary>
    /// 标准写请求始终经过生成的服务模型及 TCP 编解码。
    /// </summary>
    private static WriteValue Write(UaNodeId id, UaDataValue value) => new() { NodeId = id, AttributeId = UaAttributeIds.Value, Value = value };

    /// <summary>
    /// 后继读取核对被拒绝请求无副作用以及合法请求的完整值。
    /// </summary>
    private static ReadValueId Read(UaNodeId id) => new() { NodeId = id, AttributeId = UaAttributeIds.Value };
}
