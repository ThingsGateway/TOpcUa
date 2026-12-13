using System;

using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>
/// 事件条件的静态值运算，空值使用三值逻辑，整数比较保留完整 UInt64 精度。
/// </summary>
internal static class UaFilterOperations
{
    /// <summary>基础运算符的固定参数数量，InList 使用变长参数，零表示不支持。</summary>
    internal static int OperandCount(FilterOperator operation) => operation switch
    {
        FilterOperator.IsNull or FilterOperator.Not => 1,
        FilterOperator.Equals or FilterOperator.GreaterThan or FilterOperator.LessThan or FilterOperator.GreaterThanOrEqual
            or FilterOperator.LessThanOrEqual or FilterOperator.Like or FilterOperator.And or FilterOperator.Or
            or FilterOperator.Cast or FilterOperator.BitwiseAnd or FilterOperator.BitwiseOr => 2,
        FilterOperator.Between => 3,
        FilterOperator.InList => -1,
        _ => 0
    };

    /// <summary>
    /// 操作数数量已在计划安装前检查；不能转换的值产生空结果，不中断其他监控项。
    /// </summary>
    internal static UaVariant Evaluate(FilterOperator operation, ReadOnlySpan<UaVariant> args, UaEvent? value, UaAddressSpace space,
        UaLikePattern? pattern, ref int likeBudget, ref int conversionBudget)
    {
        if (operation == FilterOperator.IsNull)
            return UaVariant.FromBoolean(IsNull(args[0]));
        if (operation == FilterOperator.OfType)
            return UaVariant.FromBoolean(args[0] is { Type: UaBuiltInType.NodeId, IsArray: false }
                && args[0].Value is UaNodeId type && value != null && space.IsSubtypeOf(value.EventType, type));
        if (operation == FilterOperator.Not)
            return Boolean(args[0]) is { } boolean ? UaVariant.FromBoolean(!boolean) : default;
        if (operation is FilterOperator.And or FilterOperator.Or)
        {
            var left = Boolean(args[0]);
            var right = Boolean(args[1]);
            var result = operation == FilterOperator.And
                ? left == false || right == false ? false : left == true && right == true ? true : (bool?)null
                : left == true || right == true ? true : left == false && right == false ? false : (bool?)null;
            return result.HasValue ? UaVariant.FromBoolean(result.Value) : default;
        }
        if (operation == FilterOperator.Cast)
            return args[1] is { Type: UaBuiltInType.NodeId, IsArray: false } && args[1].Value is UaNodeId target
                ? UaFilterConversions.Cast(args[0], target, space, ref conversionBudget) : default;
        if (operation == FilterOperator.InList)
        {
            var unknown = false;
            for (var index = 1; index < args.Length; index++)
            {
                var equal = Equal(args[0], args[index]);
                if (equal == true)
                    return UaVariant.FromBoolean(true);
                unknown |= equal == null;
            }
            return unknown ? default : UaVariant.FromBoolean(false);
        }
        if (operation == FilterOperator.Between)
        {
            if (IsNull(args[0]) || IsNull(args[1]) || IsNull(args[2]))
                return default;
            var low = Compare(args[0], args[1]);
            var high = Compare(args[0], args[2]);
            return UaVariant.FromBoolean(low.HasValue && high.HasValue && low >= 0 && high <= 0);
        }
        if (operation == FilterOperator.Like)
        {
            if (IsNull(args[0]) || IsNull(args[1]))
                return default;
            var text = StringValue(args[0]);
            var expression = StringValue(args[1]);
            if (text == null || expression == null)
                return UaVariant.FromBoolean(false);
            if (pattern == null && !UaLikePattern.TryCompile(expression, ref likeBudget, out pattern))
                return likeBudget <= 0 ? default : UaVariant.FromBoolean(false);
            var matches = pattern!.Matches(text, ref likeBudget);
            return matches.HasValue ? UaVariant.FromBoolean(matches.Value) : default;
        }
        if (operation is FilterOperator.BitwiseAnd or FilterOperator.BitwiseOr)
            return Bitwise(args[0], args[1], operation == FilterOperator.BitwiseAnd);
        if (operation == FilterOperator.Equals)
        {
            var equal = Equal(args[0], args[1]);
            return equal.HasValue ? UaVariant.FromBoolean(equal.Value) : default;
        }
        if (IsNull(args[0]) || IsNull(args[1]))
            return default;
        var comparison = Compare(args[0], args[1]);
        if (!comparison.HasValue)
            return UaVariant.FromBoolean(false);
        return UaVariant.FromBoolean(operation switch
        {
            FilterOperator.GreaterThan => comparison > 0,
            FilterOperator.LessThan => comparison < 0,
            FilterOperator.GreaterThanOrEqual => comparison >= 0,
            FilterOperator.LessThanOrEqual => comparison <= 0,
            _ => false
        });
    }

    /// <summary>
    /// 空数组及协议可空内置类型按各自默认值判空，数值零和 Boolean false 均不是空值。
    /// </summary>
    internal static bool IsNull(UaVariant value)
    {
        if (value.Type == UaBuiltInType.Null)
            return true;
        if (value.IsArray)
            return value.Value is not Array array || array.Length == 0;
        if (value.Type is >= UaBuiltInType.Boolean and <= UaBuiltInType.Double or UaBuiltInType.StatusCode)
            return false;
        return value.Type switch
        {
            UaBuiltInType.DateTime => value.GetDateTime() == DateTime.MinValue,
            UaBuiltInType.Guid => value.Value is not Guid guid || guid == Guid.Empty,
            UaBuiltInType.NodeId => value.Value is not UaNodeId node || node.IsNull,
            UaBuiltInType.ExpandedNodeId => value.Value is not UaExpandedNodeId expanded || expanded.NodeId.IsNull && string.IsNullOrEmpty(expanded.NamespaceUri),
            UaBuiltInType.QualifiedName => value.Value is not UaQualifiedName name || name.NamespaceIndex == 0 && string.IsNullOrEmpty(name.Name),
            UaBuiltInType.LocalizedText => !value.TryGetLocalizedText(out var text) || string.IsNullOrEmpty(text.Text) && string.IsNullOrEmpty(text.Locale),
            UaBuiltInType.ExtensionObject => value.Value is not UaExtensionObject extension || extension.EncodingId.IsNull,
            _ => value.Value == null
        };
    }

    /// <summary>
    /// 空数组和 null 数组在同一数据类型中相等，其他空操作数仍然返回未知；不兼容的非空类型返回 false。
    /// </summary>
    private static bool? Equal(UaVariant left, UaVariant right)
    {
        if (left.IsArray && right.IsArray && left.Type == right.Type && IsNull(left) && IsNull(right))
            return true;
        if (IsNull(left) || IsNull(right))
            return null;
        if (left.IsArray || right.IsArray)
            return left.Type == right.Type && left.IsArray == right.IsArray && UaValueOperations.ContentEquals(left, right);
        return Compare(left, right) == 0;
    }

    /// <summary>
    /// LIKE 支持 String 和 LocalizedText 的文本，其他类型不隐式调用 ToString 扩大匹配范围。
    /// </summary>
    internal static string? StringValue(UaVariant value)
    {
        if (value.IsArray)
            return null;
        return value.Type switch
        {
            UaBuiltInType.String => value.Value as string,
            UaBuiltInType.LocalizedText when value.TryGetLocalizedText(out var text) => text.Text,
            _ => null
        };
    }

    /// <summary>
    /// 条件只接纳标量 Boolean，整数和非空字符串不能按 CLR 真值隐式接纳。
    /// </summary>
    private static bool? Boolean(UaVariant value)
    {
        return value is { Type: UaBuiltInType.Boolean, IsArray: false } ? value.GetBoolean() : null;
    }

    /// <summary>
    /// 整数之间使用十进制精确域，浮点参与时才按 IEEE 数值域比较；非同类对象不能凭 ToString 相等。
    /// </summary>
    internal static int? Compare(UaVariant left, UaVariant right)
    {
        if (IsNull(left) || IsNull(right))
            return null;
        if (left.IsArray || right.IsArray)
            return left.Type == right.Type && left.IsArray == right.IsArray
                ? UaValueOperations.ContentEquals(left, right) ? 0 : null : null;
        if (IsNumeric(left.Type) && IsNumeric(right.Type))
        {
            if (left.Type <= UaBuiltInType.UInt64 && right.Type <= UaBuiltInType.UInt64)
                return Integer(left).CompareTo(Integer(right));
            var first = Floating(left);
            var second = Floating(right);
            return double.IsNaN(first) || double.IsNaN(second) ? null : first.CompareTo(second);
        }
        if (left.Type != right.Type)
        {
            if (left.Type == UaBuiltInType.String)
            {
                var first = UaFilterConversions.ConvertValue(left, right.Type);
                return first.Type == right.Type ? Compare(first, right) : null;
            }
            var converted = UaFilterConversions.ConvertValue(right, left.Type);
            return converted.Type == left.Type ? Compare(left, converted) : null;
        }
        return left.Type switch
        {
            UaBuiltInType.String or UaBuiltInType.XmlElement => string.CompareOrdinal((string?)left.Value, (string?)right.Value),
            UaBuiltInType.Boolean => left.GetBoolean().CompareTo(right.GetBoolean()),
            UaBuiltInType.DateTime => UaFilterConversions.Utc(left.GetDateTime()).CompareTo(UaFilterConversions.Utc(right.GetDateTime())),
            UaBuiltInType.StatusCode => left.GetStatusCode().CompareTo(right.GetStatusCode()),
            UaBuiltInType.ByteString when left.Value is byte[] a && right.Value is byte[] b => a.AsSpan().SequenceCompareTo(b),
            _ => UaValueOperations.ContentEquals(left, right) ? 0 : null
        };
    }

    /// <summary>
    /// 标准数值类型在生成类型编号中连续，Boolean 不属于此数值域。
    /// </summary>
    private static bool IsNumeric(UaBuiltInType type) => type is >= UaBuiltInType.SByte and <= UaBuiltInType.Double;

    /// <summary>
    /// 所有六十四位有符号与无符号整数都能精确存入 decimal，避免 double 的五十三位有效数限制。
    /// </summary>
    private static decimal Integer(UaVariant value)
    {
        return value.Type switch
        {
            UaBuiltInType.SByte => value.GetSByte(),
            UaBuiltInType.Byte => value.GetByte(),
            UaBuiltInType.Int16 => value.GetInt16(),
            UaBuiltInType.UInt16 => value.GetUInt16(),
            UaBuiltInType.Int32 => value.GetInt32(),
            UaBuiltInType.UInt32 => value.GetUInt32(),
            UaBuiltInType.Int64 => value.GetInt64(),
            UaBuiltInType.UInt64 => value.GetUInt64(),
            _ => throw new InvalidOperationException("The filter value is not an integer.")
        };
    }

    /// <summary>
    /// 仅当浮点参与运算时进行标准浮点提升。
    /// </summary>
    private static double Floating(UaVariant value)
    {
        return value.Type switch
        {
            UaBuiltInType.Float => value.GetFloat(),
            UaBuiltInType.Double => value.GetDouble(),
            _ => (double)Integer(value)
        };
    }

    /// <summary>
    /// 位操作保留共同整数存储类型，异型整数提升至可容纳的六十四位域，不能容纳时返回空。
    /// </summary>
    private static UaVariant Bitwise(UaVariant left, UaVariant right, bool and)
    {
        if (left.IsArray || right.IsArray || left.Type is < UaBuiltInType.SByte or > UaBuiltInType.UInt64
            || right.Type is < UaBuiltInType.SByte or > UaBuiltInType.UInt64)
            return default;
        var type = left.Type == right.Type ? left.Type
            : left.Type == UaBuiltInType.UInt64 || right.Type == UaBuiltInType.UInt64 ? UaBuiltInType.UInt64 : UaBuiltInType.Int64;
        try
        {
            if (type == UaBuiltInType.UInt64)
            {
                var first = checked((ulong)Integer(left));
                var second = checked((ulong)Integer(right));
                return UaVariant.FromUInt64(and ? first & second : first | second);
            }
            var a = checked((long)Integer(left));
            var b = checked((long)Integer(right));
            return UaFilterConversions.ConvertValue(UaVariant.FromInt64(and ? a & b : a | b), type);
        }
        catch (OverflowException)
        {
            return default;
        }
    }

}
