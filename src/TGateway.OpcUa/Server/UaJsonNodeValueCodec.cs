using System;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TGateway.OpcUa;

/// <summary>JSON DOM的显式内置值转换，普通数字和数组直接读取，标准包装复用已生成协议JSON读取器。</summary>
internal static partial class UaJsonNodeValueCodec
{
    /// <summary>严格UTF8检查在分配输出前拒绝孤立代理，不把损坏文本悄悄替换。</summary>
    private static readonly UTF8Encoding Utf8 = new(false, true);

    /// <summary>每个数组元素共用外层配额与URI上下文，生成分派只缓存静态方法组。</summary>
    private delegate T ReadElement<T>(JsonNode? node, UaTextEncodingContext context, UaEncodingLimits limits, ref UaValueOperationContext budget);

    /// <summary>null数组和空数组分别保留，先扣减准确元素存储及深度再逐项执行静态读取。</summary>
    private static T[]? ReadArray<T>(JsonNode? node, UaTextEncodingContext context, UaEncodingLimits limits,
        ref UaValueOperationContext budget, ReadElement<T> read)
    {
        if (node == null) return null;
        if (node is not JsonArray values) throw Invalid();
        budget.CheckArray(values.Count, System.Runtime.CompilerServices.Unsafe.SizeOf<T>());
        budget.EnterStructure();
        try
        {
            var result = new T[values.Count];
            for (var index = 0; index < result.Length; index++) result[index] = read(values[index], context, limits, ref budget);
            return result;
        }
        finally { budget.ExitStructure(); }
    }

    /// <summary>准确CLR或解析后的JSON数字不经过Double中转；不匹配值明确失败。</summary>
    private static T Scalar<T>(JsonNode? node)
    {
        if (node is JsonValue value && value.TryGetValue<T>(out var result)) return result;
        throw Invalid();
    }

    /// <summary>手工构造DOM的整数存储可准确转换到声明宽度，拒绝小数截断、溢出及大整数的浮点精度丢失。</summary>
    private static T Number<T>(JsonNode? node, ref UaValueOperationContext budget) where T : INumber<T>
    {
        if (node is not JsonValue value) throw Invalid();
        if (value.TryGetValue<JsonElement>(out var element)) return ParsedNumber<T>(element, ref budget);
        if ((typeof(T) == typeof(float) || typeof(T) == typeof(double)) && value.TryGetValue<string>(out var special))
            return Floating<T>(special);
        if (value.TryGetValue<T>(out var exact)) return exact;
        if (value.TryGetValue<sbyte>(out var i8)) return ConvertNumber<T, sbyte>(i8);
        if (value.TryGetValue<byte>(out var u8)) return ConvertNumber<T, byte>(u8);
        if (value.TryGetValue<short>(out var i16)) return ConvertNumber<T, short>(i16);
        if (value.TryGetValue<ushort>(out var u16)) return ConvertNumber<T, ushort>(u16);
        if (value.TryGetValue<int>(out var i32)) return ConvertNumber<T, int>(i32);
        if (value.TryGetValue<uint>(out var u32)) return ConvertNumber<T, uint>(u32);
        if (value.TryGetValue<long>(out var i64)) return ConvertNumber<T, long>(i64);
        if (value.TryGetValue<ulong>(out var u64)) return ConvertNumber<T, ulong>(u64);
        if (value.TryGetValue<decimal>(out var precise)) return ConvertNumber<T, decimal>(precise);
        if (value.TryGetValue<double>(out var wide)) return ConvertNumber<T, double>(wide);
        if (value.TryGetValue<float>(out var narrow)) return ConvertNumber<T, float>(narrow);
        throw Invalid();
    }

    /// <summary>解析后的整数保留完整宽度，浮点小数按目标格式读取；整数精度丢失、非数字和溢出都明确拒绝。</summary>
    private static T ParsedNumber<T>(JsonElement element, ref UaValueOperationContext budget) where T : INumber<T>
    {
        if (element.ValueKind == JsonValueKind.String && (typeof(T) == typeof(float) || typeof(T) == typeof(double)))
            return Floating<T>(element.GetString());
        if (element.ValueKind != JsonValueKind.Number) throw Invalid();
        if (element.TryGetInt64(out var signed))
        {
            if (signed == 0 && typeof(T) == typeof(float) && element.TryGetSingle(out var singleZero)) return T.CreateChecked(singleZero);
            if (signed == 0 && typeof(T) == typeof(double) && element.TryGetDouble(out var doubleZero)) return T.CreateChecked(doubleZero);
            return ConvertNumber<T, long>(signed);
        }
        if (element.TryGetUInt64(out var unsigned)) return ConvertNumber<T, ulong>(unsigned);
        if (typeof(T) != typeof(float) && typeof(T) != typeof(double))
        {
            var text = element.GetRawText(); budget.Claim(24L + text.Length * 2L);
            if (T.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var integer)) return integer;
            throw Invalid();
        }
        if (element.TryGetDecimal(out var precise) && decimal.Truncate(precise) == precise && precise != 0)
            return ConvertNumber<T, decimal>(precise);
        if (typeof(T) == typeof(float) && element.TryGetSingle(out var narrow) && float.IsFinite(narrow)) return T.CreateChecked(narrow);
        if (typeof(T) == typeof(double) && element.TryGetDouble(out var wide) && double.IsFinite(wide)) return T.CreateChecked(wide);
        throw Invalid();
    }

    /// <summary>非有限浮点只接受标准JSON特殊文本，普通数字字符串不能绕过数值类型检查。</summary>
    private static T Floating<T>(string? text) where T : INumber<T>
        => T.CreateChecked(text switch { "NaN" => double.NaN, "Infinity" => double.PositiveInfinity, "-Infinity" => double.NegativeInfinity, _ => throw Invalid() });

    /// <summary>转换后反向核对准确值，防止整数截断或不可表示的浮点值被静默提交。</summary>
    private static T ConvertNumber<T, TSource>(TSource value) where T : INumber<T> where TSource : INumber<TSource>
    {
        try
        {
            var result = T.CreateChecked(value);
            if (TSource.CreateChecked(result) != value && !(T.IsNaN(result) && TSource.IsNaN(value))) throw Invalid();
            return result;
        }
        catch (Exception exception) when (exception is OverflowException or NotSupportedException)
        { throw new UaException(UaStatusCodes.BadTypeMismatch, "The JSON number cannot be represented by its declared UA type.", exception); }
    }

    /// <summary>完整Int64及UInt64支持JSON整数或标准十进制文本，拒绝空白、溢出和小数。</summary>
    private static T Wide<T>(JsonNode? node, ref UaValueOperationContext budget) where T : IBinaryInteger<T>
    {
        if (node is JsonValue value)
        {
            if (value.TryGetValue<T>(out var number)) return number;
            if (value.TryGetValue<string>(out var text) && text != null
                && T.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out number)) return number;
        }
        return Number<T>(node, ref budget);
    }

    /// <summary>文本只允许真实JSON字符串，UTF8字段与累计分配预算分别核对，不调用任意对象ToString。</summary>
    private static string? Text(JsonNode? node, ref UaValueOperationContext budget)
    {
        if (node == null) return null;
        var value = Scalar<string>(node);
        int bytes;
        try { bytes = Utf8.GetByteCount(value); }
        catch (EncoderFallbackException exception) { throw new UaException(UaStatusCodes.BadTypeMismatch, "The JSON value contains invalid UTF-16 text.", exception); }
        if (bytes > budget.Limits.MaxByteStringLength) throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The JSON text exceeds its byte limit.");
        budget.Claim(24L + value.Length * 2L);
        return value;
    }

    /// <summary>仅标准包装需要局部JSON正文，写入器有实际字节上限，遍历不执行JsonValue自定义对象序列化。</summary>
    private static byte[] ProtocolJson(JsonNode? node, UaTextEncodingContext context, UaEncodingLimits limits, ref UaValueOperationContext budget)
    {
        using var output = new UaModelExportStream(limits.MaxMessageLength);
        using (var writer = new Utf8JsonWriter(output, new JsonWriterOptions { MaxDepth = limits.MaxDepth }))
        { WriteDom(writer, node, ref budget); writer.Flush(); }
        budget.Claim(output.Length);
        return output.ToArray();
    }

    /// <summary>受限DOM遍历只接受内置JSON标量，任何自定义对象都明确拒绝，不调用JSON反射或字符串兜底。</summary>
    private static void WriteDom(Utf8JsonWriter writer, JsonNode? node, ref UaValueOperationContext budget)
    {
        if (node == null) { writer.WriteNullValue(); return; }
        budget.EnterStructure();
        try
        {
            if (node is JsonObject properties)
            {
                budget.CheckArray(properties.Count, IntPtr.Size * 2); writer.WriteStartObject();
                foreach (var property in properties)
                {
                    int keyBytes;
                    try { keyBytes = Utf8.GetByteCount(property.Key); }
                    catch (EncoderFallbackException exception) { throw new UaException(UaStatusCodes.BadTypeMismatch, "The JSON property contains invalid UTF-16 text.", exception); }
                    if (keyBytes > budget.Limits.MaxByteStringLength) throw Invalid();
                    budget.Claim(property.Key.Length * 2L); writer.WritePropertyName(property.Key); WriteDom(writer, property.Value, ref budget);
                }
                writer.WriteEndObject(); return;
            }
            if (node is JsonArray array)
            {
                budget.CheckArray(array.Count, IntPtr.Size); writer.WriteStartArray();
                foreach (var item in array) WriteDom(writer, item, ref budget);
                writer.WriteEndArray(); return;
            }
            var scalar = (JsonValue)node;
            if (scalar.TryGetValue<string>(out var text)) writer.WriteStringValue(Text(node, ref budget));
            else if (scalar.TryGetValue<bool>(out var boolean)) writer.WriteBooleanValue(boolean);
            else if (scalar.TryGetValue<sbyte>(out var i8)) writer.WriteNumberValue(i8);
            else if (scalar.TryGetValue<byte>(out var u8)) writer.WriteNumberValue(u8);
            else if (scalar.TryGetValue<short>(out var i16)) writer.WriteNumberValue(i16);
            else if (scalar.TryGetValue<ushort>(out var u16)) writer.WriteNumberValue(u16);
            else if (scalar.TryGetValue<int>(out var i32)) writer.WriteNumberValue(i32);
            else if (scalar.TryGetValue<uint>(out var u32)) writer.WriteNumberValue(u32);
            else if (scalar.TryGetValue<long>(out var signed)) writer.WriteNumberValue(signed);
            else if (scalar.TryGetValue<ulong>(out var unsigned)) writer.WriteNumberValue(unsigned);
            else if (scalar.TryGetValue<decimal>(out var precise)) writer.WriteNumberValue(precise);
            else if (scalar.TryGetValue<double>(out var number) && double.IsFinite(number)) writer.WriteNumberValue(number);
            else if (scalar.TryGetValue<float>(out var single) && float.IsFinite(single)) writer.WriteNumberValue(single);
            else if (scalar.TryGetValue<DateTime>(out var date)) writer.WriteStringValue(date);
            else if (scalar.TryGetValue<Guid>(out var guid)) writer.WriteStringValue(guid);
            else if (scalar.TryGetValue<byte[]>(out var bytes)) { budget.CheckByteString(bytes.Length); writer.WriteBase64StringValue(bytes); }
            else throw Invalid();
        }
        finally { budget.ExitStructure(); }
    }

    /// <summary>DOM形状和声明不一致属于类型错误，不能以成功默认值掩盖。</summary>
    private static UaException Invalid() => new(UaStatusCodes.BadTypeMismatch, "The JSON node does not match its declared UA value type.");
}
