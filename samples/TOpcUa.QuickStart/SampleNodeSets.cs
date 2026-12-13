using System;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.QuickStart;

/// <summary>
/// 用独立 TCP 客户端观察 NodeSet 安装、同 URI 替换、卸载和重新安装，不依赖网关宿主。
/// </summary>
internal static class SampleNodeSets
{
    /// <summary>
    /// 模型 URI 与宿主 URI 分开，源索引一在目标服务器中按实际 URI 定位。
    /// </summary>
    private const string ModelUri = "urn:topcua:sample:runtime-model";

    /// <summary>
    /// 源模型值可来自文件或网络，本例构造两份完整文档以便一次命令演示生命周期。
    /// </summary>
    private static UaNodeSet Document(int value, string version) => UaNodeSet.Parse(Encoding.UTF8.GetBytes($$"""
        <UANodeSet xmlns="http://opcfoundation.org/UA/2011/03/UANodeSet.xsd" xmlns:uax="http://opcfoundation.org/UA/2008/02/Types.xsd">
          <NamespaceUris><Uri>{{ModelUri}}</Uri></NamespaceUris>
          <Models><Model ModelUri="{{ModelUri}}" Version="{{version}}" /></Models>
          <UAVariable NodeId="ns=1;s=Temperature" BrowseName="1:Temperature" DataType="{{UaNodeIds.Int32}}"><References>
            <Reference ReferenceType="{{UaNodeIds.Organizes}}" IsForward="false">{{UaNodeIds.ObjectsFolder}}</Reference>
            <Reference ReferenceType="{{UaNodeIds.HasTypeDefinition}}">{{UaNodeIds.BaseDataVariableType}}</Reference>
          </References><Value><uax:Int32>{{value}}</uax:Int32></Value></UAVariable>
        </UANodeSet>
        """));

    /// <summary>
    /// 同一会话确认值和状态，卸载后的旧实例退役，重新安装仍复用原命名空间位置。
    /// </summary>
    internal static async Task RunAsync(string endpoint, CancellationToken cancellationToken)
    {
        await using var server = new UaServer("urn:topcua:sample:nodeset-host");
        server.AddressSpace.InstallNodeSets(new[] { Document(21, "1.0") }, cancellationToken);
        await server.StartAsync(endpoint, cancellationToken);
        await using var client = new UaClient();
        await client.ConnectAsync(endpoint, cancellationToken);
        await client.OpenSessionAsync(cancellationToken);
        var namespaces = (await client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { new ReadValueId { NodeId = UaNodeIds.NamespaceArray, AttributeId = UaAttributeIds.Value } }
        }, cancellationToken)).Results!.Single();
        var index = Array.IndexOf((string[])namespaces.Value!.Value.Value!, ModelUri);
        if (index < 0) throw new InvalidOperationException("The installed model URI was not published.");
        var id = new UaNodeId("Temperature", checked((ushort)index));
        await VerifyAsync(client, id, UaStatusCodes.Good, 21, cancellationToken);
        server.AddressSpace.TryGetNode(id, out var original);
        server.AddressSpace.InstallNodeSets(new[] { Document(22, "2.0") }, cancellationToken);
        await VerifyAsync(client, id, UaStatusCodes.Good, 22, cancellationToken);
        if (original!.Read(UaAttributeIds.Value).StatusCode != UaStatusCodes.BadNodeIdUnknown
            || server.AddressSpace.GetNodeSetModels().Single().Version != "2.0")
            throw new InvalidOperationException("The previous model instance was not retired.");
        server.AddressSpace.RemoveNodeSets(new[] { ModelUri }, cancellationToken);
        await VerifyAsync(client, id, UaStatusCodes.BadNodeIdUnknown, 0, cancellationToken);
        server.AddressSpace.InstallNodeSets(new[] { Document(23, "3.0") }, cancellationToken);
        await VerifyAsync(client, id, UaStatusCodes.Good, 23, cancellationToken);
        Console.WriteLine("PASS: NodeSet installed, replaced, removed and reinstalled over TCP; URI identity stayed stable.");
    }

    /// <summary>
    /// 逐次读取真实协议结果，失败状态不读取缺失 Variant，成功则核对实际业务值。
    /// </summary>
    private static async Task VerifyAsync(UaClient client, UaNodeId id, uint status, int value, CancellationToken cancellationToken)
    {
        var result = (await client.ReadAsync(new ReadRequest
        {
            TimestampsToReturn = TimestampsToReturn.Neither,
            NodesToRead = new[] { new ReadValueId { NodeId = id, AttributeId = UaAttributeIds.Value } }
        }, cancellationToken)).Results!.Single();
        if (result.StatusCode != status || status == UaStatusCodes.Good && result.Value!.Value.GetInt32() != value)
            throw new InvalidOperationException("The runtime NodeSet value or lifecycle status did not match.");
    }
}
