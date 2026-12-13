using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.QuickStart;

/// <summary>
/// 独立Part17例子通过源生成客户端真实调用四方法，校验递归搜索、逐项错误、物化引用及删除后继续读值。
/// </summary>
internal static class SampleAliasNames
{
    /// <summary>
    /// 分类和变量均使用应用命名空间的具名身份，标准方法编号只取自生成常量。
    /// </summary>
    private static readonly UaNodeId CategoryId = new("Aliases/Plant", 1), ValueId = new("Plant/Temperature", 1);

    /// <summary>
    /// 例子在显式环回None端点运行，自定义分类明确允许演示用线上变更；标准根仍保留默认权限。
    /// </summary>
    internal static async Task RunAsync(string endpoint, CancellationToken cancellationToken)
    {
        await using var server = new UaServer();
        server.AddressSpace.AddNode(new UaNode(ValueId, NodeClass.Variable, new(1, "Temperature"), new("温度"),
            UaNodeIds.Double, new(UaVariant.FromDouble(23.5))));
        server.Aliases.AddCategory(new() { Id = CategoryId, BrowseName = new(1, "Plant"), RequireSecurityAdminForMutations = false });
        await server.StartAsync(endpoint, cancellationToken);
        await using var client = new UaClient(); await client.ConnectAsync(endpoint, cancellationToken); await client.OpenSessionAsync(cancellationToken);
        var aliases = new UaAliasNamesClient(client); var target = new UaExpandedNodeId(ValueId);
        var added = await aliases.AddAliasesToCategoryAsync(CategoryId, new[] { "温度😀", "温度😀", "" }, new[] { target, target, target },
            Array.Empty<string>(), UaNodeIds.AliasFor, cancellationToken);
        if (!added.SequenceEqual(new[] { UaStatusCodes.Good, UaStatusCodes.BadBrowseNameDuplicated, UaStatusCodes.BadBrowseNameInvalid }))
            throw new InvalidOperationException("The alias mutation did not preserve its ordered per-item statuses.");
        var found = await aliases.FindAliasAsync(UaNodeIds.Aliases, "温度_", UaNodeIds.NonHierarchicalReferences, cancellationToken);
        var verbose = await aliases.FindAliasVerboseAsync(CategoryId, "%", UaNodeIds.AliasFor, cancellationToken);
        if (found.Length != 1 || found[0].AliasName != new UaQualifiedName(1, "温度😀") || !found[0].ReferencedNodes!.SequenceEqual(new[] { target })
            || verbose.Length != 1 || verbose[0].AliasNameCategoryId != CategoryId || verbose[0].ServerUris is not [""])
            throw new InvalidOperationException("The alias query did not preserve Unicode, target or category identity.");
        var browse = await client.BrowseAsync(new()
        {
            NodesToBrowse = new[] { new BrowseDescription { NodeId = CategoryId,
            ReferenceTypeId = UaNodeIds.Organizes, BrowseDirection = BrowseDirection.Forward, ResultMask = UaBrowseResultMasks.All } }
        }, cancellationToken);
        var materialized = browse.Results!.Single().References!.Single();
        var references = await client.BrowseAsync(new()
        {
            NodesToBrowse = new[] { new BrowseDescription { NodeId = materialized.NodeId.NodeId,
            ReferenceTypeId = UaNodeIds.AliasFor, BrowseDirection = BrowseDirection.Forward, ResultMask = UaBrowseResultMasks.All } }
        }, cancellationToken);
        if (materialized.BrowseName != new UaQualifiedName(1, "温度😀") || references.Results!.Single().References!.Single().NodeId != target)
            throw new InvalidOperationException("The materialized alias did not expose its actual target.");
        var deleted = await aliases.DeleteAliasesFromCategoryAsync(CategoryId, new[] { "温度😀", "温度😀" }, new[] { target, target }, cancellationToken);
        if (!deleted.SequenceEqual(new[] { UaStatusCodes.Good, UaStatusCodes.BadNotFound })
            || (await aliases.FindAliasAsync(CategoryId, "%", default, cancellationToken)).Length != 0)
            throw new InvalidOperationException("The alias deletion did not preserve the remaining directory.");
        var value = await client.ReadAsync(new() { NodesToRead = new[] { new ReadValueId { NodeId = ValueId, AttributeId = UaAttributeIds.Value } } }, cancellationToken);
        if (value.Results!.Single().Value?.GetDouble() != 23.5) throw new InvalidOperationException("Deleting an alias modified its business target.");
        await client.CloseSessionAsync(new CloseSessionRequest { DeleteSubscriptions = true }, cancellationToken);
        Console.WriteLine("PASS: four source-generated alias methods, Unicode recursive lookup, exact statuses, materialized targets and independent value lifetime.");
    }
}
