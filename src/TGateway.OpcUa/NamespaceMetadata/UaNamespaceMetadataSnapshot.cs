using System;
using System.Globalization;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 发布前验证并独占全部可变输入，普通授权直接使用编译表，不复制DTO或重复解析范围。
/// </summary>
internal sealed class UaNamespaceMetadataSnapshot
{
    /// <summary>元数据字符串和URI的字符预算，同时约束自动生成节点身份的长度。</summary>
    internal const int MaximumTextLength = 4096;
    /// <summary>静态数字范围属于低频声明，以有界目录避免注册阶段无限放大内存。</summary>
    internal const int MaximumNumericRanges = 1024;
    /// <summary>只在所属注册内部借用的配置，公共读取通过Capture返回深副本。</summary>
    internal UaNamespaceMetadata Metadata { get; }
    /// <summary>默认第一层权限的不可变编译表，缺失和空表仍分别保留线表示。</summary>
    internal UaRolePermissions? RolePermissions { get; }
    /// <summary>默认第二层按同一角色求交，不能把两个角色的权限拼接放行。</summary>
    internal UaRolePermissions? UserRolePermissions { get; }
    /// <summary>在模型事务之前验证所有字段，非法配置不能留下部分节点或新默认权限。</summary>
    internal UaNamespaceMetadataSnapshot(UaNamespaceMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        Text(metadata.NamespaceUri); Text(metadata.NamespaceVersion); Text(metadata.StaticStringNodeIdPattern);
        if (!Uri.TryCreate(metadata.NamespaceUri, UriKind.Absolute, out _) || metadata.NamespaceUri.AsSpan().ContainsAny('\r', '\n', '\t')
            || metadata.NamespaceUri.AsSpan().Trim().Length != metadata.NamespaceUri.Length)
            throw new ArgumentException("An absolute namespace URI is required.", nameof(metadata));
        if (metadata.NamespacePublicationDate.Kind != DateTimeKind.Utc)
            throw new ArgumentException("The namespace publication date must use UTC.", nameof(metadata));
        if (metadata.StaticNodeIdTypes == null || metadata.StaticNodeIdTypes.Length > 4)
            throw new ArgumentException("The static identifier kind list is invalid.", nameof(metadata));
        var kinds = 0;
        foreach (var kind in metadata.StaticNodeIdTypes)
        {
            if (kind is < IdType.Numeric or > IdType.Opaque || (kinds & 1 << (int)kind) != 0)
                throw new ArgumentException("Static identifier kinds must be valid and unique.", nameof(metadata));
            kinds |= 1 << (int)kind;
        }
        if (metadata.StaticNumericNodeIdRange == null || metadata.StaticNumericNodeIdRange.Length > MaximumNumericRanges)
            throw new ArgumentException("The static numeric identifier range list exceeds its limit.", nameof(metadata));
        foreach (var range in metadata.StaticNumericNodeIdRange)
        {
            Text(range);
            var input = range.AsSpan(); var separator = input.IndexOf(':');
            if (separator < 0 ? !Unsigned(input, out _) : !Unsigned(input[..separator], out var lower)
                || !Unsigned(input[(separator + 1)..], out var upper) || lower > upper)
                throw new ArgumentException("A static numeric identifier range must be a UInt32 value or closed interval.", nameof(metadata));
        }
        if (metadata.DefaultAccessRestrictions is { } restrictions) UaAuthorizationPolicy.ValidateRestrictions(restrictions);
        if (metadata.ModelVersion != null)
        {
            Text(metadata.ModelVersion);
            if (!SemanticVersion(metadata.ModelVersion.AsSpan()))
                throw new ArgumentException("The model version must be a valid semantic version string.", nameof(metadata));
        }
        RolePermissions = metadata.DefaultRolePermissions == null ? null : new UaRolePermissions(metadata.DefaultRolePermissions);
        UserRolePermissions = metadata.DefaultUserRolePermissions == null ? null : new UaRolePermissions(metadata.DefaultUserRolePermissions);
        Metadata = Copy(metadata);
    }

    /// <summary>返回值与输入配置、已发布目录及其他读取均不共享可变数组和角色对象。</summary>
    internal UaNamespaceMetadata Capture() => Copy(Metadata);

    /// <summary>字符串不做文化或URI归一化，长度有界且不能包含破坏XML/线表示的空字符。</summary>
    private static void Text(string? value)
    {
        if (value == null || value.Length > MaximumTextLength || value.AsSpan().Contains('\0'))
            throw new ArgumentException("Namespace metadata text is null, contains a null character or exceeds its limit.");
        for (var index = 0; index < value.Length; index++)
        {
            if (!char.IsSurrogate(value[index])) continue;
            if (!char.IsHighSurrogate(value[index]) || index + 1 == value.Length || !char.IsLowSurrogate(value[++index]))
                throw new ArgumentException("Namespace metadata text contains an unpaired UTF-16 surrogate.");
        }
    }

    /// <summary>数字标识允许完整UInt32宽度，拒绝符号、空白、第二个分隔符及溢出。</summary>
    private static bool Unsigned(ReadOnlySpan<char> value, out uint number)
        => uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out number);

    /// <summary>语义版本直接按ASCII语法扫描，不编译正则或把任意长度版本段缩窄为整数。</summary>
    private static bool SemanticVersion(ReadOnlySpan<char> value)
    {
        var plus = value.IndexOf('+');
        if (plus >= 0)
        {
            if (!Identifiers(value[(plus + 1)..], false)) return false;
            value = value[..plus];
        }
        var dash = value.IndexOf('-');
        if (dash >= 0)
        {
            if (!Identifiers(value[(dash + 1)..], true)) return false;
            value = value[..dash];
        }
        for (var part = 0; part < 3; part++)
        {
            var dot = value.IndexOf('.');
            if (part < 2 && dot < 0 || part == 2 && dot >= 0) return false;
            var segment = dot < 0 ? value : value[..dot];
            if (segment.IsEmpty || segment.Length > 1 && segment[0] == '0') return false;
            foreach (var character in segment) if (character is < '0' or > '9') return false;
            value = dot < 0 ? default : value[(dot + 1)..];
        }
        return true;
    }

    /// <summary>预发布纯数字段禁止前导零，构建元数据允许前导零，各段不能为空。</summary>
    private static bool Identifiers(ReadOnlySpan<char> value, bool prerelease)
    {
        while (true)
        {
            var dot = value.IndexOf('.'); var segment = dot < 0 ? value : value[..dot];
            if (segment.IsEmpty) return false;
            var numeric = true;
            foreach (var character in segment)
            {
                if (character is >= '0' and <= '9') continue;
                numeric = false;
                if (character is not (>= 'a' and <= 'z' or >= 'A' and <= 'Z' or '-')) return false;
            }
            if (prerelease && numeric && segment.Length > 1 && segment[0] == '0') return false;
            if (dot < 0) return true;
            value = value[(dot + 1)..];
        }
    }

    /// <summary>配置只在安装和公开返回时深复制，授权及字段投影借用内部稳定快照。</summary>
    private static UaNamespaceMetadata Copy(UaNamespaceMetadata source) => source with
    {
        StaticNodeIdTypes = source.StaticNodeIdTypes.AsSpan().ToArray(),
        StaticNumericNodeIdRange = source.StaticNumericNodeIdRange.AsSpan().ToArray(),
        DefaultRolePermissions = CopyRoles(source.DefaultRolePermissions),
        DefaultUserRolePermissions = CopyRoles(source.DefaultUserRolePermissions)
    };

    /// <summary>角色DTO是可变引用，复制数组之外还逐项复制，防止宿主或响应修改已发布配置。</summary>
    private static RolePermissionType[]? CopyRoles(RolePermissionType[]? source)
    {
        if (source == null) return null;
        var result = new RolePermissionType[source.Length];
        for (var index = 0; index < result.Length; index++)
            result[index] = new() { RoleId = source[index].RoleId, Permissions = source[index].Permissions };
        return result;
    }
}
