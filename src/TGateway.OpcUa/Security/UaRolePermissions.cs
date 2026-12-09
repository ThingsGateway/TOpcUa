using System;
using System.Collections.Generic;
using System.Threading;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 安装时编译的独占角色权限表，重复角色求并集，运行时查询不重复建立字典或编码正文。
/// </summary>
internal sealed class UaRolePermissions
{
    /// <summary>
    /// 完整标准权限集合，拒绝保留位；零权限条目仍可明确拒绝该角色。
    /// </summary>
    internal const PermissionType All = PermissionType.Browse | PermissionType.ReadRolePermissions | PermissionType.WriteAttribute
        | PermissionType.WriteRolePermissions | PermissionType.WriteHistorizing | PermissionType.Read | PermissionType.Write
        | PermissionType.ReadHistory | PermissionType.InsertHistory | PermissionType.ModifyHistory | PermissionType.DeleteHistory
        | PermissionType.ReceiveEvents | PermissionType.Call | PermissionType.AddReference | PermissionType.RemoveReference
        | PermissionType.DeleteNode | PermissionType.AddNode;

    /// <summary>
    /// 配置和回调均有相同角色数量边界，拒绝无限展开的宿主输入。
    /// </summary>
    internal const int MaximumRoles = 1024;

    /// <summary>
    /// 按稳定角色身份保存合并后的位集合，发布后不再修改。
    /// </summary>
    private readonly Dictionary<UaNodeId, PermissionType> _permissions;

    /// <summary>
    /// 首次属性读取时缓存独占编码；普通授权只查询权限表，外部响应不能改写已发布的正文。
    /// </summary>
    private UaExtensionObject[]? _encoded;

    /// <summary>
    /// 保留空声明与属性缺失的区别，权限选择时空声明仍回退默认值。
    /// </summary>
    internal bool IsEmpty => _permissions.Count == 0;

    /// <summary>
    /// 验证全部条目后编译合并表，调用方后续修改DTO不会改变已安装权限。
    /// </summary>
    internal UaRolePermissions(RolePermissionType[] values)
    {
        if (values.Length > MaximumRoles)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The role permission list exceeds its limit.");
        _permissions = new Dictionary<UaNodeId, PermissionType>(values.Length);
        foreach (var value in values)
        {
            if (value == null || value.RoleId.IsNull || (value.Permissions & ~All) != 0)
                throw new UaException(UaStatusCodes.BadNodeAttributesInvalid, "A role permission entry has an invalid role or permission mask.");
            _permissions.TryGetValue(value.RoleId, out var previous);
            _permissions[value.RoleId] = previous | value.Permissions;
        }
    }

    /// <summary>
    /// 缺失角色具有零权限，不因其他角色具有同一个权限位而跨角色求交放行。
    /// </summary>
    internal PermissionType Get(UaNodeId role) => _permissions.TryGetValue(role, out var permissions) ? permissions : default;

    /// <summary>
    /// 属性响应取得自己的数组，不能替换已安装表中固定的元素顺序或编码身份。
    /// </summary>
    internal UaExtensionObject[] Encode()
    {
        var encoded = Volatile.Read(ref _encoded) ?? CreateEncoded();
        var values = new UaExtensionObject[encoded.Length];
        for (var index = 0; index < values.Length; index++)
            values[index] = encoded[index] with { Body = encoded[index].Body?.AsSpan().ToArray() };
        return values;
    }

    /// <summary>首次读取在私有权限表锁内发布完整正文，后续读取只需取得已发布数组。</summary>
    private UaExtensionObject[] CreateEncoded()
    {
        lock (_permissions)
        {
            var encoded = _encoded;
            if (encoded == null)
            {
                encoded = _permissions.Count == 0 ? Array.Empty<UaExtensionObject>() : new UaExtensionObject[_permissions.Count];
                var index = 0;
                foreach (var entry in _permissions)
                    encoded[index++] = UaMessageEncoding.EncodeExtension(new RolePermissionType { RoleId = entry.Key, Permissions = entry.Value });
                Volatile.Write(ref _encoded, encoded);
            }
            return encoded;
        }
    }
}
