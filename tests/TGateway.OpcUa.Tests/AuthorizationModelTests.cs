using System;
using System.Text;

using NUnit.Framework;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 标准NodeSet声明沿真实URI绑定和模型事务安装，权限默认值、节点覆盖及失败回滚均从访问结果观察。
/// </summary>
public sealed class AuthorizationModelTests
{
    /// <summary>
    /// 模型URI和源角色正文固定，目标应用已经占据索引一，因此必须映射为索引二。
    /// </summary>
    private const string ModelUri = "urn:authorization-model", SourceRole = "ns=1;s=Role";

    /// <summary>
    /// 模型权限及安全限制默认值都正确绑定，节点的非空表和显式零限制能够覆盖默认声明。
    /// </summary>
    [Test]
    public void ModelDefaultsAndNodeOverridesBindRolesByNamespaceUri()
    {
        var space = new UaAddressSpace("urn:authorization-host");
        space.InstallNodeSets(new[] { Parse(Document()) });
        Assert.That(space.TryGetNode(new UaNodeId("Default", 2), out var inherited), Is.True);
        Assert.That(space.TryGetNode(new UaNodeId("Override", 2), out var overridden), Is.True);
        var encrypted = Context(space, MessageSecurityMode.SignAndEncrypt);
        Assert.That(inherited!.ReadAuthorized(UaAttributeIds.Value, encrypted).Value!.Value.GetInt32(), Is.EqualTo(42));
        Assert.That(encrypted.Check(inherited, PermissionType.Write), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(encrypted.Check(overridden!, PermissionType.Read), Is.EqualTo(UaStatusCodes.BadUserAccessDenied));
        Assert.That(encrypted.Check(overridden!, PermissionType.Write), Is.EqualTo(UaStatusCodes.Good));
        var signed = Context(space, MessageSecurityMode.Sign);
        Assert.That(signed.Check(inherited, PermissionType.Read), Is.EqualTo(UaStatusCodes.BadSecurityModeInsufficient));
        Assert.That(signed.Check(overridden!, PermissionType.Write), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(inherited.Read(UaAttributeIds.RolePermissions).StatusCode, Is.EqualTo(UaStatusCodes.BadAttributeIdInvalid));
        var permissions = encrypted.UserPermissions(inherited);
        Assert.That(permissions, Has.Length.EqualTo(2));
        var role = (RolePermissionType)UaMessageEncoding.DecodeExtension(permissions[1])!;
        Assert.That(role.RoleId, Is.EqualTo(new UaNodeId("Role", 2)));
        Assert.That(role.Permissions, Is.EqualTo(PermissionType.Read | PermissionType.Browse));
    }

    /// <summary>
    /// 非法正文、空角色、保留位和未知子元素均原子拒绝，失败替换保留原节点、模型版本与访问结果。
    /// </summary>
    [TestCase("permission-text", UaStatusCodes.BadDecodingError)]
    [TestCase("restriction-text", UaStatusCodes.BadDecodingError)]
    [TestCase("null-role", UaStatusCodes.BadNodeAttributesInvalid)]
    [TestCase("permission-bits", UaStatusCodes.BadNodeAttributesInvalid)]
    [TestCase("restriction-bits", UaStatusCodes.BadNodeAttributesInvalid)]
    [TestCase("unknown-element", UaStatusCodes.BadNodeAttributesInvalid)]
    public void InvalidRoleDeclarationsCannotPartiallyReplaceAModel(string partition, uint expected)
    {
        var space = new UaAddressSpace("urn:authorization-host");
        space.InstallNodeSets(new[] { Parse(Document()) });
        var id = new UaNodeId("Default", 2);
        space.TryGetNode(id, out var original);
        var input = Document("2.0");
        var validPermissions = $"Permissions=\"{(uint)(PermissionType.Read | PermissionType.Browse)}\"";
        var validRestrictions = $"AccessRestrictions=\"{(ushort)AccessRestrictionType.EncryptionRequired}\"";
        input = partition switch
        {
            "permission-text" => input.Replace(validPermissions, "Permissions=\"invalid\"", StringComparison.Ordinal),
            "restriction-text" => input.Replace(validRestrictions, "AccessRestrictions=\"invalid\"", StringComparison.Ordinal),
            "null-role" => input.Replace(SourceRole, default(UaNodeId).ToString(), StringComparison.Ordinal),
            "permission-bits" => input.Replace(validPermissions, $"Permissions=\"{uint.MaxValue}\"", StringComparison.Ordinal),
            "restriction-bits" => input.Replace(validRestrictions, $"AccessRestrictions=\"{ushort.MaxValue}\"", StringComparison.Ordinal),
            _ => input.Replace("</RolePermissions>", "<Unknown /></RolePermissions>", StringComparison.Ordinal)
        };
        Assert.That(input, Is.Not.EqualTo(Document("2.0")));
        var failure = Assert.Throws<UaException>(() => space.InstallNodeSets(new[] { Parse(input) }));
        Assert.That(failure!.StatusCode, Is.EqualTo(expected));
        Assert.That(space.ModelVersion, Is.EqualTo(1));
        Assert.That(space.TryGetNode(id, out var current), Is.True);
        Assert.That(current, Is.SameAs(original));
        Assert.That(current!.ReadAuthorized(UaAttributeIds.Value, Context(space, MessageSecurityMode.SignAndEncrypt)).Value!.Value.GetInt32(), Is.EqualTo(42));
    }

    /// <summary>
    /// 正常文档解析使用实际UTF8入口，不构造或修改内部XElement状态。
    /// </summary>
    private static UaNodeSet Parse(string document) => UaNodeSet.Parse(Encoding.UTF8.GetBytes(document));

    /// <summary>
    /// 源模型角色一映射到目标目录角色二，通道模式独立于角色分配。
    /// </summary>
    private static UaAuthorizationContext Context(UaAddressSpace space, MessageSecurityMode mode) => new(space,
        new UaAuthorizationPolicy(new UaAuthorizationOptions { ResolveRoles = _ => new[] { new UaNodeId("Role", 2) } }),
        new UaAuthenticatedUser(UserTokenType.UserName, "operator", "urn:authorization-client", new UaNodeId("session")), mode, TimeProvider.System);

    /// <summary>
    /// 标准值和权限位均由具名模型生成，测试XML不维护另一套裸标准编号。
    /// </summary>
    private static string Document(string version = "1.0") => $$"""
        <UANodeSet xmlns="http://opcfoundation.org/UA/2011/03/UANodeSet.xsd" xmlns:uax="http://opcfoundation.org/UA/2008/02/Types.xsd">
          <NamespaceUris><Uri>{{ModelUri}}</Uri></NamespaceUris>
          <Models><Model ModelUri="{{ModelUri}}" Version="{{version}}" AccessRestrictions="{{(ushort)AccessRestrictionType.EncryptionRequired}}">
            <RolePermissions><RolePermission Permissions="{{(uint)(PermissionType.Read | PermissionType.Browse)}}">{{SourceRole}}</RolePermission></RolePermissions>
          </Model></Models>
          <UAVariable NodeId="ns=1;s=Default" BrowseName="1:Default" DataType="{{UaNodeIds.Int32}}">
            <Value><uax:Int32>42</uax:Int32></Value>
          </UAVariable>
          <UAVariable NodeId="ns=1;s=Override" BrowseName="1:Override" DataType="{{UaNodeIds.Int32}}" AccessRestrictions="0">
            <RolePermissions><RolePermission Permissions="{{(uint)PermissionType.Write}}">{{SourceRole}}</RolePermission></RolePermissions>
            <Value><uax:Int32>7</uax:Int32></Value>
          </UAVariable>
        </UANodeSet>
        """;
}
