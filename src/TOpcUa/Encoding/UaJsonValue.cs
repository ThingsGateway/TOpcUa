using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;

namespace TOpcUa;

/// <summary>在产品裸值 JSON 与协议原生值之间转换，保留声明类型和矩阵形状。</summary>
public static class UaJsonValue
{
    /// <summary>产品值使用完整字段及数值枚举；具体类型的外层标记由声明决定。</summary>
    private static readonly UaJsonEncodingOptions JsonOptions = UaJsonEncodingOptions.Verbose with
        { EnumerationAsNumber = true, OmitDefaultVariantValues = true };

    /// <summary>仅编码值本身，状态与双时标由调用方各自的 DTO 承载。</summary>
    public static JsonElement ToJson(UaDataValue dataValue, UaTextEncodingContext? context = null,
        UaNodeId? declaredDataTypeId = null, UaEncodingLimits? limits = null)
    {
        if (dataValue.Value is not { } value || value.Type == UaBuiltInType.Null) return JsonElement.Parse("null");
        using var encoded = JsonDocument.Parse(UaJsonEncoding.EncodeVariant(value, context, limits, JsonOptions));
        var root = encoded.RootElement;
        if (declaredDataTypeId is { } type && RequiresSelfDescription(type)) return root.Clone();
        if (value.Dimensions == null)
        {
            if (root.TryGetProperty("Value", out var body)) return body.Clone();
            if (value.Type != UaBuiltInType.DateTime) return JsonElement.Parse("null");
            var timestamp = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(timestamp))
                writer.WriteStringValue(DateTime.SpecifyKind(value.GetDateTime(), DateTimeKind.Utc));
            using var dateTime = JsonDocument.Parse(timestamp.WrittenMemory);
            return dateTime.RootElement.Clone();
        }
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("Array");
            root.GetProperty("Value").WriteTo(writer);
            writer.WritePropertyName("Dimensions");
            root.GetProperty("Dimensions").WriteTo(writer);
            writer.WriteEndObject();
        }
        using var matrix = JsonDocument.Parse(buffer.WrittenMemory);
        return matrix.RootElement.Clone();
    }

    /// <summary>由节点声明构造原生值；抽象数值必须携带具体 UaType，禁止猜测数值宽度。</summary>
    public static UaVariant FromJson(JsonElement json, UaNodeId dataTypeId, UaTextEncodingContext? context = null,
        int declaredValueRank = UaValueRanks.Any, UaTypeDescriptor? descriptor = null)
    {
        if (json.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return default;
        if (RequiresSelfDescription(dataTypeId) && json.ValueKind == JsonValueKind.Object
            && json.TryGetProperty("UaType", out _))
        {
            var encoded = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(encoded)) json.WriteTo(writer);
            var described = UaJsonEncoding.DecodeVariant(encoded.WrittenSpan, context);
            ValidateNumericDeclaration(dataTypeId, described);
            return described;
        }
        var (type, structure) = ResolveEncodingType(dataTypeId, descriptor);
        var body = json;
        JsonElement? dimensions = null;
        List<JsonElement>? flattened = null;
        int[]? shape = null;
        if (declaredValueRank != UaValueRanks.Scalar && json.ValueKind == JsonValueKind.Object
            && !json.TryGetProperty("UaTypeId", out _) && json.TryGetProperty("Array", out var array)
            && json.TryGetProperty("Dimensions", out var matrixDimensions))
        {
            body = array;
            if (matrixDimensions.ValueKind != JsonValueKind.Array || matrixDimensions.GetArrayLength() < 2)
                throw new UaException(UaStatusCodes.BadDecodingError, "A product matrix requires at least two dimensions.");
            dimensions = matrixDimensions;
        }
        else if (declaredValueRank >= 2 && json.ValueKind == JsonValueKind.Array)
        {
            shape = new int[declaredValueRank];
            flattened = new();
            FlattenMatrix(json, 0, shape, flattened);
        }
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("UaType", (byte)type);
            writer.WritePropertyName("Value");
            if (flattened == null) WriteValue(writer, body, type, structure ? dataTypeId : null, context);
            else
            {
                writer.WriteStartArray();
                foreach (var item in flattened) WriteValue(writer, item, type, structure ? dataTypeId : null, context);
                writer.WriteEndArray();
            }
            if (dimensions is { } dimensionValue)
            {
                writer.WritePropertyName("Dimensions");
                dimensionValue.WriteTo(writer);
            }
            else if (shape != null)
            {
                writer.WritePropertyName("Dimensions");
                writer.WriteStartArray();
                foreach (var size in shape) writer.WriteNumberValue(size);
                writer.WriteEndArray();
            }
            writer.WriteEndObject();
        }
        return UaJsonEncoding.DecodeVariant(buffer.WrittenSpan, context);
    }

    /// <summary>调用方需要 CLR 对象时才装箱，内部协议路径直接保留 UaVariant。</summary>
    public static object? ToOpcUaValue(JsonElement json, UaNodeId dataTypeId, UaTextEncodingContext? context = null,
        int declaredValueRank = UaValueRanks.Any) => FromJson(json, dataTypeId, context, declaredValueRank).Value;

    /// <summary>将已物化的 JSON 字典、数组或标量按明确模型编码，只构造一次协议 JSON 缓冲。</summary>
    public static UaVariant FromJsonValue(object? value, UaNodeId dataTypeId, UaTextEncodingContext context,
        UaTypeDescriptor? descriptor = null)
        => FromJsonValue(value, dataTypeId, context, UaValueRanks.Any, descriptor);

    /// <summary>按声明秩区分标量结构和矩阵包装；结构自带 UaTypeId 时始终作为结构解释。</summary>
    public static UaVariant FromJsonValue(object? value, UaNodeId dataTypeId, UaTextEncodingContext context,
        int declaredValueRank, UaTypeDescriptor? descriptor = null)
    {
        if (value == null) return default;
        if (value is JsonElement element) return FromJson(element, dataTypeId, context, declaredValueRank, descriptor);
        if (RequiresSelfDescription(dataTypeId) && value is IDictionary<string, object?> described
            && described.ContainsKey("UaType"))
        {
            var encoded = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(encoded))
                JsonSerializer.Serialize(writer, value, UaValueJsonContext.ValueOptions.GetTypeInfo(typeof(object)));
            var result = UaJsonEncoding.DecodeVariant(encoded.WrittenSpan, context);
            ValidateNumericDeclaration(dataTypeId, result);
            return result;
        }
        var (type, structure) = ResolveEncodingType(dataTypeId, descriptor);
        var structureType = structure ? dataTypeId : (UaNodeId?)null;
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("UaType", (byte)type);
            writer.WritePropertyName("Value");
            if (declaredValueRank != UaValueRanks.Scalar && value is IDictionary<string, object?> matrix
                && !matrix.ContainsKey("UaTypeId") && matrix.TryGetValue("Array", out var array)
                && matrix.TryGetValue("Dimensions", out var dimensions))
            {
                var rank = dimensions switch
                {
                    JsonElement { ValueKind: JsonValueKind.Array } json => json.GetArrayLength(),
                    Array { Rank: 1 } sizes => sizes.Length,
                    System.Collections.ICollection sizes => sizes.Count,
                    _ => 0
                };
                if (rank < 2)
                    throw new UaException(UaStatusCodes.BadDecodingError, "A product matrix requires at least two dimensions.");
                WriteModelValue(writer, array, structureType, context, type);
                writer.WritePropertyName("Dimensions");
                JsonSerializer.Serialize(writer, dimensions, UaValueJsonContext.ValueOptions.GetTypeInfo(typeof(object)));
            }
            else WriteModelValue(writer, value, structureType, context, type);
            writer.WriteEndObject();
        }
        return UaJsonEncoding.DecodeVariant(buffer.WrittenSpan, context);
    }

    /// <summary>只为结构根补充声明身份，嵌套字段由模型 codec 解释，空数组保留数组形状。</summary>
    /// <remarks>CLR 允许同宽有符号与无符号数组相互匹配，整数快路径按真实数组类型保留数值语义。</remarks>
    private static void WriteModelValue(Utf8JsonWriter writer, object? value, UaNodeId? structureType,
        UaTextEncodingContext context, UaBuiltInType type)
    {
        if (value is object[] array)
        {
            writer.WriteStartArray();
            foreach (var item in array) WriteModelValue(writer, item, structureType, context, type);
            writer.WriteEndArray();
        }
        else if (type is UaBuiltInType.Int64 or UaBuiltInType.UInt64 && value != null)
        {
            switch (value)
            {
                case long integer:
                    WriteInteger(writer, integer);
                    break;
                case ulong integer:
                    WriteInteger(writer, integer);
                    break;
                case long[] integers when integers.GetType() == typeof(long[]):
                    writer.WriteStartArray();
                    foreach (var integer in integers) WriteInteger(writer, integer);
                    writer.WriteEndArray();
                    break;
                case ulong[] integers when integers.GetType() == typeof(ulong[]):
                    writer.WriteStartArray();
                    foreach (var integer in integers) WriteInteger(writer, integer);
                    writer.WriteEndArray();
                    break;
                case Array integers:
                    writer.WriteStartArray();
                    foreach (var integer in integers) WriteModelValue(writer, integer, null, context, type);
                    writer.WriteEndArray();
                    break;
                default:
                    writer.WriteStringValue(Convert.ToString(value, CultureInfo.InvariantCulture));
                    break;
            }
        }
        else if (structureType is { } dataTypeId && value is IDictionary<string, object?> fields)
        {
            writer.WriteStartObject();
            if (!fields.ContainsKey("UaTypeId")) writer.WriteString("UaTypeId", context.FormatNodeId(dataTypeId));
            foreach (var field in fields)
            {
                writer.WritePropertyName(field.Key);
                JsonSerializer.Serialize(writer, field.Value, UaValueJsonContext.ValueOptions.GetTypeInfo(typeof(object)));
            }
            writer.WriteEndObject();
        }
        else JsonSerializer.Serialize(writer, value, UaValueJsonContext.ValueOptions.GetTypeInfo(typeof(object)));
    }

    /// <summary>两个 JSON 入口共用声明解析，标量别名保留存储宽度，抽象数值要求显式运行类型。</summary>
    private static (UaBuiltInType Type, bool Structure) ResolveEncodingType(UaNodeId dataTypeId, UaTypeDescriptor? descriptor)
    {
        if (descriptor?.Kind is UaTypeKind.Enumeration or UaTypeKind.ScalarAlias or UaTypeKind.IntegerOptionSet)
            return (descriptor.EnumStorage, false);
        if (dataTypeId.NamespaceIndex != 0 || dataTypeId.Kind != 0 || dataTypeId.NumericIdentifier > 29)
            return (UaBuiltInType.ExtensionObject, true);
        if (dataTypeId.NumericIdentifier is 26 or 27 or 28)
            throw new UaException(UaStatusCodes.BadDecodingError, "An abstract numeric value requires its concrete UaType.");
        return (dataTypeId.NumericIdentifier == 29 ? UaBuiltInType.Int32 : (UaBuiltInType)dataTypeId.NumericIdentifier, false);
    }

    /// <summary>按运行值判断是否需要保留结构 JSON，避免把原生结构暴露给普通变量转换器。</summary>
    public static bool IsComplexValue(UaVariant value) => value.Type == UaBuiltInType.ExtensionObject;

    /// <summary>普通数组直接交付最终 CLR 存储，Variant 和矩阵按原维度投影。</summary>
    public static object? ToObject(UaVariant value)
    {
        if (value.Dimensions is { Length: > 0 } dimensions && value.Value is Array matrix)
        {
            var offset = 0;
            return ProjectMatrix(matrix, dimensions, 0, ref offset);
        }
        if (value.Value is not UaVariant[] variants) return value.Value;
        var result = new object?[variants.Length];
        for (var index = 0; index < result.Length; index++) result[index] = ToObject(variants[index]);
        return result;
    }

    /// <summary>仅在产品边界把行优先矩阵展开为嵌套数组，游标属于本次投影。</summary>
    private static object?[] ProjectMatrix(Array values, int[] dimensions, int depth, ref int offset)
    {
        var result = new object?[dimensions[depth]];
        for (var index = 0; index < result.Length; index++)
        {
            if (depth + 1 < dimensions.Length) result[index] = ProjectMatrix(values, dimensions, depth + 1, ref offset);
            else
            {
                var item = values.GetValue(offset++);
                result[index] = item is UaVariant nested ? ToObject(nested) : item;
            }
        }
        return result;
    }

    /// <summary>数值和 BaseDataType 声明不丢弃运行值的实际内建类型。</summary>
    public static bool RequiresSelfDescription(UaNodeId type) => type.NamespaceIndex == 0 && type.Kind == 0
        && type.NumericIdentifier is 24 or 26 or 27 or 28;

    /// <summary>抽象数值的族约束在进入写服务之前执行，错误不退化为默认值。</summary>
    private static void ValidateNumericDeclaration(UaNodeId declaration, UaVariant value)
    {
        if (declaration.NumericIdentifier == 24 || value.Type == UaBuiltInType.Null) return;
        if (value is { Type: UaBuiltInType.Variant, IsArray: true, Value: UaVariant[] elements })
        {
            foreach (var element in elements) ValidateNumericDeclaration(declaration, element);
            return;
        }
        var type = value.Type;
        var valid = declaration.NumericIdentifier switch
        {
            26 => type is >= UaBuiltInType.SByte and <= UaBuiltInType.Double,
            27 => type is UaBuiltInType.SByte or UaBuiltInType.Int16 or UaBuiltInType.Int32 or UaBuiltInType.Int64,
            28 => type is UaBuiltInType.Byte or UaBuiltInType.UInt16 or UaBuiltInType.UInt32 or UaBuiltInType.UInt64,
            _ => true
        };
        if (!valid) throw new UaException(UaStatusCodes.BadDecodingError, "The concrete value does not match the declared numeric family.");
    }

    /// <summary>完整整数按十进制字符串交给协议解码器，接受产品 JSON 的精确数值输入。</summary>
    private static void WriteValue(Utf8JsonWriter writer, JsonElement value, UaBuiltInType type,
        UaNodeId? structureType, UaTextEncodingContext? context)
    {
        if (value.ValueKind == JsonValueKind.Array)
        {
            writer.WriteStartArray();
            foreach (var item in value.EnumerateArray()) WriteValue(writer, item, type, structureType, context);
            writer.WriteEndArray();
        }
        else if (value.ValueKind == JsonValueKind.Number && type == UaBuiltInType.Int64)
            WriteInteger(writer, value.GetInt64());
        else if (value.ValueKind == JsonValueKind.Number && type == UaBuiltInType.UInt64)
            WriteInteger(writer, value.GetUInt64());
        else if (structureType is { } declaration && value.ValueKind == JsonValueKind.Object)
            WriteStructure(writer, value, declaration, context);
        else value.WriteTo(writer);
    }

    /// <summary>六十四位整数最多二十个十进制字符，栈内格式化后仍按精确字符串写入 UA JSON。</summary>
    private static void WriteInteger<T>(Utf8JsonWriter writer, T value) where T : struct, IUtf8SpanFormattable
    {
        Span<byte> digits = stackalloc byte[20];
        value.TryFormat(digits, out var written, default, CultureInfo.InvariantCulture);
        writer.WriteStringValue(digits[..written]);
    }

    /// <summary>规则嵌套矩阵按行优先展开，维度不一致或空维度在写入前拒绝。</summary>
    private static void FlattenMatrix(JsonElement value, int depth, int[] dimensions, List<JsonElement> values)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() == 0)
            throw new UaException(UaStatusCodes.BadDecodingError, "Each matrix dimension must be a non-empty array.");
        var length = value.GetArrayLength();
        if (dimensions[depth] != 0 && dimensions[depth] != length)
            throw new UaException(UaStatusCodes.BadDecodingError, "The matrix must be rectangular.");
        dimensions[depth] = length;
        foreach (var item in value.EnumerateArray())
        {
            if (depth + 1 == dimensions.Length)
            {
                if (item.ValueKind == JsonValueKind.Array)
                    throw new UaException(UaStatusCodes.BadDecodingError, "The matrix rank exceeds its declaration.");
                values.Add(item);
            }
            else FlattenMatrix(item, depth + 1, dimensions, values);
        }
    }

    /// <summary>每个结构元素携带明确身份，数组和矩阵继续共用协议 Variant 解码入口。</summary>
    private static void WriteStructure(Utf8JsonWriter writer, JsonElement json, UaNodeId type, UaTextEncodingContext? context)
    {
        writer.WriteStartObject();
        if (!json.TryGetProperty("UaTypeId", out _))
            writer.WriteString("UaTypeId", context?.FormatNodeId(type) ?? type.ToString());
        foreach (var property in json.EnumerateObject()) property.WriteTo(writer);
        writer.WriteEndObject();
    }

}
