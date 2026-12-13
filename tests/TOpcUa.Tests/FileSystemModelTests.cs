using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>
/// 源生成文件签名的线上可发现性与原子地址空间方法事务，失败不能发布半个可调用节点。
/// </summary>
public sealed class FileSystemModelTests
{
    /// <summary>官方挂载采用HasComponent时，目录查找仍可发现并调用真实文件方法，不能只支持Organizes。</summary>
    [Test]
    public async Task ComponentMountedDirectoryCanBeDiscoveredAndUsedOverTcp()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fixture = await FileSystemFixture.CreateAsync(timeout.Token);
        fixture.Server.AddressSpace.ApplyUpdate(new UaAddressSpaceUpdate(
            addedReferences: new[] { new UaModelReference(UaNodeIds.FileSystem, UaNodeIds.HasComponent, fixture.Mount.RootId) },
            removedReferences: new[] { new UaModelReference(UaNodeIds.FileSystem, UaNodeIds.Organizes, fixture.Mount.RootId) }));
        var root = await fixture.Files.FindChildAsync(UaNodeIds.FileSystem, "Files", timeout.Token);
        Assert.That(root, Is.EqualTo(fixture.Mount.RootId));
        var file = await fixture.Files.CreateFileAsync(root, "component.bin", true, timeout.Token);
        await fixture.Files.WriteFileAsync(file.FileNodeId, file.FileHandle, new byte[] { 3, 7 }, timeout.Token);
        await fixture.Files.CloseFileAsync(file.FileNodeId, file.FileHandle, timeout.Token);
        Assert.That(await System.IO.File.ReadAllBytesAsync(System.IO.Path.Combine(fixture.DirectoryPath, "component.bin"), timeout.Token),
            Is.EqualTo(new byte[] { 3, 7 }));
    }

    /// <summary>挂载后宿主改动原角色数组或DTO，不能使随后创建的文件与目录丢失原有调用权限。</summary>
    [TestCase(false, TestName = "FileMountSnapshot_RolePermissions")]
    [TestCase(true, TestName = "FileMountSnapshot_UserRolePermissions")]
    public async Task MountedPermissionsAreIndependentOfLaterHostMutation(bool userPermissions)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        const PermissionType permissions = PermissionType.Browse | PermissionType.Read | PermissionType.Call | PermissionType.ReadRolePermissions;
        var roles = new[] { new RolePermissionType { RoleId = UaNodeIds.WellKnownRoleAnonymous, Permissions = permissions } };
        var options = new UaFileSystemOptions
        {
            NodeOptions = new UaNodeOptions
            {
                RolePermissions = userPermissions ? null : roles,
                UserRolePermissions = userPermissions ? roles : null
            }
        };
        await using var fixture = await FileSystemFixture.CreateAsync(timeout.Token, options);
        roles[0].Permissions = PermissionType.Browse;
        roles[0] = new RolePermissionType { RoleId = UaNodeIds.WellKnownRoleAnonymous, Permissions = PermissionType.Browse };
        var directory = await fixture.Files.CreateDirectoryAsync(fixture.Mount.RootId, "snapshot", timeout.Token);
        var file = await fixture.Files.CreateFileAsync(directory, "child.bin", true, timeout.Token);
        await fixture.Files.WriteFileAsync(file.FileNodeId, file.FileHandle, new byte[] { 8, 9 }, timeout.Token);
        await fixture.Files.CloseFileAsync(file.FileNodeId, file.FileHandle, timeout.Token);
        Assert.That(await System.IO.File.ReadAllBytesAsync(System.IO.Path.Combine(fixture.DirectoryPath, "snapshot", "child.bin"), timeout.Token),
            Is.EqualTo(new byte[] { 8, 9 }));
    }

    /// <summary>每个文件/目录方法的实例签名必须与标准声明一致，Delete使用标准规定的浏览名。</summary>
    [Test]
    public async Task EveryGeneratedFileMethodPublishesExactArgumentMetadata()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fixture = await FileSystemFixture.CreateAsync(timeout.Token);
        var file = await fixture.Files.CreateFileAsync(fixture.Mount.RootId, "model.bin", cancellationToken: timeout.Token);
        foreach (var descriptor in UaFileMethods.All)
        {
            if (descriptor.TypeId == UaNodeIds.TemporaryFileTransferType) continue;
            var owner = descriptor.TypeId == UaNodeIds.FileType ? file.FileNodeId : fixture.Mount.RootId;
            var browse = await fixture.Client.BrowseAsync(new BrowseRequest
            {
                NodesToBrowse = new[] { new BrowseDescription
            {
                NodeId = owner, BrowseDirection = BrowseDirection.Forward, ReferenceTypeId = UaNodeIds.HasComponent,
                NodeClassMask = (uint)NodeClass.Method, ResultMask = UaBrowseResultMasks.All
            } }
            }, timeout.Token);
            Assert.That(browse.Results, Has.Length.EqualTo(1));
            Assert.That(browse.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
            var method = browse.Results[0].References!.Single(item => item.BrowseName == new UaQualifiedName(0, descriptor.Name));
            var metadata = await fixture.PropertiesAsync(method.NodeId.NodeId, timeout.Token);
            var inputs = (UaExtensionObject[])metadata["InputArguments"].Value!;
            AssertArguments(inputs, descriptor.Inputs);
            if (descriptor.Outputs.Length != 0) AssertArguments((UaExtensionObject[])metadata["OutputArguments"].Value!, descriptor.Outputs);
            else Assert.That(metadata.ContainsKey("OutputArguments"), Is.False);
        }
        Assert.That(fixture.Server.AddressSpace.TryGetNode(UaNodeIds.FileType, out var type), Is.True);
        Assert.That(type!.NodeClass, Is.EqualTo(NodeClass.ObjectType));
    }

    /// <summary>缺失、错误或重复的参数元数据全部拒绝，事务版本、对象关系和新节点均保持未提交。</summary>
    [TestCase("missing", TestName = "BoundMethodTransaction_MissingMetadata")]
    [TestCase("wrong", TestName = "BoundMethodTransaction_WrongSignature")]
    [TestCase("duplicate", TestName = "BoundMethodTransaction_DuplicateMetadata")]
    public void IncompleteBoundMethodTransactionsDoNotPublishNodes(string fault)
    {
        var space = new UaAddressSpace("urn:test:file-method-transaction");
        var owner = new UaNodeId("TransactionOwner", 1);
        var methodId = new UaNodeId("TransactionMethod", 1);
        var inputId = new UaNodeId("TransactionInput", 1);
        var signature = new[] { new Argument { Name = "Value", DataType = UaNodeIds.UInt32, ValueRank = UaValueRanks.Scalar } };
        var method = new UaMethod(signature, null, static (_, _) => ValueTask.FromResult(new CallMethodResult()));
        var nodes = new List<UaNode>
        {
            new(owner, NodeClass.Object, new UaQualifiedName(1, "Owner"), new UaLocalizedText("Owner"), typeDefinition: UaNodeIds.BaseObjectType),
            new(methodId, NodeClass.Method, new UaQualifiedName(1, "Method"), new UaLocalizedText("Method"), method: method)
        };
        var references = new List<UaModelReference> { new(owner, UaNodeIds.HasComponent, methodId) };
        if (fault != "missing")
        {
            var metadataMethod = fault == "wrong" ? new UaMethod(new[] { new Argument { Name = "Other", DataType = UaNodeIds.UInt64 } }, null,
                static (_, _) => ValueTask.FromResult(new CallMethodResult())) : method;
            nodes.Add(metadataMethod.CreateArgumentsNode(inputId, true));
            references.Add(new(methodId, UaNodeIds.HasProperty, inputId));
            if (fault == "duplicate")
            {
                var duplicateId = new UaNodeId("TransactionDuplicateInput", 1);
                nodes.Add(method.CreateArgumentsNode(duplicateId, true));
                references.Add(new(methodId, UaNodeIds.HasProperty, duplicateId));
            }
        }
        var version = space.ModelVersion;
        Assert.Throws<ArgumentException>(() => space.ApplyUpdate(new UaAddressSpaceUpdate(nodes, addedReferences: references)));
        Assert.That(space.ModelVersion, Is.EqualTo(version));
        foreach (var node in nodes) Assert.That(space.TryGetNode(node.NodeId, out _), Is.False);
        var validNodes = new[] { nodes[0], nodes[1], method.CreateArgumentsNode(inputId, true) };
        var validReferences = new[] { new UaModelReference(owner, UaNodeIds.HasComponent, methodId), new UaModelReference(methodId, UaNodeIds.HasProperty, inputId) };
        space.ApplyUpdate(new UaAddressSpaceUpdate(validNodes, addedReferences: validReferences));
        Assert.That(space.TryGetNode(methodId, out var installed), Is.True);
        Assert.That(installed!.Method, Is.SameAs(method));
        Assert.That(space.ModelVersion, Is.GreaterThan(version));
    }

    /// <summary>解码真实线上Argument数组，逐字段核对名称、类型、秩和顺序，不仅比较属性数量。</summary>
    private static void AssertArguments(UaExtensionObject[] actual, Argument[] expected)
    {
        Assert.That(actual, Has.Length.EqualTo(expected.Length));
        for (var index = 0; index < actual.Length; index++)
        {
            var argument = (Argument)UaMessageEncoding.DecodeExtension(actual[index])!;
            Assert.That(argument.Name, Is.EqualTo(expected[index].Name));
            Assert.That(argument.DataType, Is.EqualTo(expected[index].DataType));
            Assert.That(argument.ValueRank, Is.EqualTo(UaValueRanks.Scalar));
        }
    }
}
