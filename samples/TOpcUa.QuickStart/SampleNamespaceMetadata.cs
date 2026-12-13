using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa.QuickStart;

/// <summary>Part5例子通过真实TCP读取自动目录、更新命名空间权限及导出文件，旧读者保留原正文。</summary>
internal static class SampleNamespaceMetadata
{
    /// <summary>业务模型的稳定URI与元数据对象编号、namespace0标准字段身份彼此独立。</summary>
    private const string NamespaceUri = "urn:example:namespace-metadata";
    /// <summary>文件快照使用两份有效交换文档，导出只更新明确选定的命名空间正文。</summary>
    private const string Initial = "<UANodeSet xmlns=\"http://opcfoundation.org/UA/2011/03/UANodeSet.xsd\" />",
        Exported = "<UANodeSet xmlns=\"http://opcfoundation.org/UA/2011/03/UANodeSet.xsd\"><NamespaceUris><Uri>urn:example:namespace-metadata</Uri></NamespaceUris></UANodeSet>";

    /// <summary>元数据先显式发布以挂载文件，服务器在监听前自动补齐应用URI；全部调用沿同一真实会话。</summary>
    internal static async Task RunAsync(string endpoint, CancellationToken cancellationToken)
    {
        await using var server = new UaServer("urn:example:namespace-server"); var space = server.AddressSpace;
        var index = space.RegisterNamespace(NamespaceUri);
        var variable = new UaNode(new("Temperature", index), NodeClass.Variable, new(index, "Temperature"), default, UaNodeIds.Double, new(UaVariant.FromDouble(23.5)));
        space.AddNode(variable); space.AddReference(UaNodeIds.ObjectsFolder, UaNodeIds.Organizes, variable.NodeId);
        var configuration = new UaNamespaceMetadata
        {
            NamespaceUri = NamespaceUri,
            NamespaceVersion = "1.0",
            ModelVersion = "1.0.0",
            IsNamespaceSubset = true,
            DefaultRolePermissions = Permissions(PermissionType.Read | PermissionType.Browse | PermissionType.Call)
        };
        var registration = server.NamespaceMetadata.Set(configuration);
        var content = new UaContentFileProvider(Encoding.UTF8.GetBytes(Initial), maximumBytes: 4096, mimeType: "application/xml");
        await server.NamespaceMetadata.MountNamespaceFileAsync(NamespaceUri, content, (uri, token) =>
        {
            token.ThrowIfCancellationRequested();
            if (uri != NamespaceUri) throw new InvalidOperationException("An unexpected namespace was selected for export.");
            return ValueTask.FromResult<ReadOnlyMemory<byte>>(Encoding.UTF8.GetBytes(Exported));
        }, cancellationToken: cancellationToken);
        await server.StartAsync(endpoint, cancellationToken);
        await using var client = new UaClient(); await client.ConnectAsync(endpoint, cancellationToken); await client.OpenSessionAsync(cancellationToken);
        var metadata = new UaNamespaceMetadataClient(client); var files = new UaFileSystemClient(client);
        var found = await metadata.FindAsync(NamespaceUri, cancellationToken); var value = await metadata.ReadAsync(found, cancellationToken);
        if (found != registration.NodeId || value.NamespaceVersion != "1.0" || value.ModelVersion != "1.0.0"
            || (await metadata.FindAsync(server.ApplicationUri, cancellationToken)).IsNull)
            throw new InvalidOperationException("The namespace directory did not preserve explicit and automatic metadata.");
        if ((await ReadAsync(client, variable.NodeId, cancellationToken)).Value?.GetDouble() != 23.5)
            throw new InvalidOperationException("The initial namespace permissions did not allow the business read.");
        server.NamespaceMetadata.Set(configuration with { DefaultRolePermissions = Permissions(PermissionType.Browse) });
        if ((await ReadAsync(client, variable.NodeId, cancellationToken)).StatusCode != UaStatusCodes.BadUserAccessDenied)
            throw new InvalidOperationException("The existing session did not observe namespace permission revocation.");
        server.NamespaceMetadata.Set(configuration);
        if ((await ReadAsync(client, variable.NodeId, cancellationToken)).Value?.GetDouble() != 23.5)
            throw new InvalidOperationException("The existing session did not recover after restoring namespace permissions.");
        var file = await metadata.GetNamespaceFileAsync(found, cancellationToken); var old = await files.OpenFileAsync(file, UaFileOpenMode.Read, cancellationToken);
        await metadata.ExportNamespaceAsync(file, cancellationToken); var current = await files.OpenFileAsync(file, UaFileOpenMode.Read, cancellationToken);
        if (Encoding.UTF8.GetString(await files.ReadFileAsync(file, old, 4096, cancellationToken)) != Initial
            || Encoding.UTF8.GetString(await files.ReadFileAsync(file, current, 4096, cancellationToken)) != Exported)
            throw new InvalidOperationException("The namespace export did not preserve independent old and new file snapshots.");
        await files.CloseFileAsync(file, old, cancellationToken); await files.CloseFileAsync(file, current, cancellationToken);
        if (!await server.NamespaceMetadata.UnmountNamespaceFileAsync(NamespaceUri)) throw new InvalidOperationException("The namespace file did not unmount.");
        await client.CloseSessionAsync(new() { DeleteSubscriptions = true }, cancellationToken);
        Console.WriteLine("PASS: automatic and explicit namespace metadata, current-session permission updates, namespace export, independent file snapshots and cleanup.");
    }

    /// <summary>匿名示例明确授予标准角色，空用户名或客户端自报角色不构成授权依据。</summary>
    private static RolePermissionType[] Permissions(PermissionType permission) => new[] { new RolePermissionType { RoleId = UaNodeIds.WellKnownRoleAnonymous, Permissions = permission } };

    /// <summary>逐项结果保留真实拒绝状态，读取错误不能被数值缺省掩盖。</summary>
    private static async ValueTask<UaDataValue> ReadAsync(UaClient client, UaNodeId id, CancellationToken cancellationToken)
    {
        var response = await client.ReadAsync(new() { NodesToRead = new[] { new ReadValueId { NodeId = id, AttributeId = UaAttributeIds.Value } } }, cancellationToken);
        if (response.Results is not { Length: 1 }) throw new InvalidOperationException("The business read returned an invalid result count.");
        return response.Results[0];
    }
}
