using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;

namespace TGateway.OpcUa;

/// <summary>把JSON DOM绑定到明确的UA内置类型或已注册结构，直接初始化和更新节点，不把整份JSON当String存储。</summary>
public static class UaJsonNodeValueBinding
{
    /// <summary>空值或空数组仍使用调用方明确提供的类型与固定秩，不按JSON数字宽度猜测声明。</summary>
    public static UaNodeValueBinding<JsonNode?> BuiltIn(UaBuiltInType type, int valueRank = UaValueRanks.Scalar, UaTextEncodingContext? context = null)
    {
        if (type is < UaBuiltInType.Boolean or > UaBuiltInType.DiagnosticInfo) throw new ArgumentOutOfRangeException(nameof(type));
        var bindingContext = context ?? new UaTextEncodingContext(new[] { UaNamespaceMetadataManager.StandardNamespaceUri });
        return new(new UaNodeId((uint)type), (node, limits) =>
        {
            var budget = new UaValueOperationContext(limits);
            var values = ReadField(node, type, valueRank, null, bindingContext, ref budget);
            return values is UaMatrix matrix ? new(type, matrix.Values, true, matrix.Dimensions.ToArray()) : new(type, values, valueRank >= 1);
        }, valueRank);
    }

    /// <summary>固定同一代描述器闭包，JSON对象字段按模型解析，原注册表换代后旧绑定明确拒绝。</summary>
    public static UaNodeValueBinding<JsonNode?> Structure(UaComplexTypeRegistry registry, UaNodeId dataTypeId, UaTextEncodingContext context)
    {
        ArgumentNullException.ThrowIfNull(registry); ArgumentNullException.ThrowIfNull(context);
        var descriptors = new Dictionary<UaNodeId, UaTypeDescriptor>();
        foreach (var descriptor in registry.GetDescriptors()) descriptors.Add(descriptor.DataTypeId, descriptor);
        if (!descriptors.TryGetValue(dataTypeId, out var root) || root.IsAbstract
            || root.Kind is UaTypeKind.Enumeration or UaTypeKind.ScalarAlias or UaTypeKind.IntegerOptionSet)
            throw new ArgumentException("A JSON structure binding requires a registered concrete structure.", nameof(dataTypeId));
        foreach (var descriptor in descriptors.Values)
            if (descriptor.DataTypeId.NamespaceIndex >= context.NamespaceUris.Count || descriptor.NamespaceUri.Length != 0
                && descriptor.NamespaceUri != context.NamespaceUris[descriptor.DataTypeId.NamespaceIndex])
                throw new ArgumentException("The JSON binding context does not match its descriptor namespace.", nameof(context));
        return new(dataTypeId, (node, limits) =>
        {
            var budget = new UaValueOperationContext(limits);
            var value = ReadStructure(node, root, descriptors, context, ref budget);
            return new(UaBuiltInType.ExtensionObject, registry.Encode(value, limits));
        });
    }

    /// <summary>缺失只允许可选字段或空Union，显式null保留；未知字段和多Union分支不能静默丢失。</summary>
    private static UaStructureValue ReadStructure(JsonNode? node, UaTypeDescriptor descriptor,
        Dictionary<UaNodeId, UaTypeDescriptor> descriptors, UaTextEncodingContext context, ref UaValueOperationContext budget)
    {
        if (node is not JsonObject values) throw Invalid();
        budget.EnterStructure();
        try
        {
            budget.Claim(64L + descriptor.Fields.Count * 16L);
            var result = new UaStructureValue(descriptor);
            if (descriptor.Kind == UaTypeKind.Union && values.Count > 1) throw Invalid();
            foreach (var property in values)
                if (!descriptor.TryGetFieldIndex(property.Key, out _)) throw Invalid();
            for (var index = 0; index < descriptor.Fields.Count; index++)
            {
                var field = descriptor.Fields[index];
                if (!values.TryGetPropertyValue(field.Name, out var input))
                {
                    if (descriptor.Kind != UaTypeKind.Union && !field.IsOptional) throw Invalid();
                    continue;
                }
                var storage = field.DataTypeId.NamespaceIndex == 0 && field.DataTypeId.Kind == 0
                    && field.DataTypeId.NumericIdentifier is >= (uint)UaBuiltInType.Boolean and <= (uint)UaBuiltInType.DiagnosticInfo
                    ? (UaBuiltInType)field.DataTypeId.NumericIdentifier : UaBuiltInType.Null;
                UaTypeDescriptor? nested = null;
                if (storage == UaBuiltInType.Null)
                {
                    if (!descriptors.TryGetValue(field.DataTypeId, out nested)) throw Invalid();
                    if (nested.Kind is UaTypeKind.Enumeration or UaTypeKind.ScalarAlias or UaTypeKind.IntegerOptionSet) storage = nested.EnumStorage;
                }
                if (field.AllowSubtypes) storage = UaBuiltInType.ExtensionObject;
                result[index] = ReadField(input, storage, field.IsArray ? field.ArrayRank : UaValueRanks.Scalar, nested,
                    context, ref budget, descriptors);
            }
            return result;
        }
        finally { budget.ExitStructure(); }
    }

    /// <summary>矩阵显式使用Array和Dimensions，内置数组由源生成分派创建准确存储，结构数组逐项复用同一描述器闭包。</summary>
    private static object? ReadField(JsonNode? input, UaBuiltInType storage, int rank, UaTypeDescriptor? descriptor,
        UaTextEncodingContext context, ref UaValueOperationContext budget, Dictionary<UaNodeId, UaTypeDescriptor>? descriptors = null)
    {
        if (rank > UaValueRanks.OneDimension)
        {
            if (input == null) return null;
            if (input is not JsonObject matrix || matrix.Count != 2 || !matrix.ContainsKey("Array") || matrix["Dimensions"] is not JsonArray shape || shape.Count != rank) throw Invalid();
            budget.CheckArray(rank, sizeof(int)); var dimensions = new int[rank]; long length = 1; var empty = false;
            for (var index = 0; index < rank; index++)
            {
                var dimension = shape[index] is JsonValue number && number.TryGetValue<int>(out var actual) ? actual : -1;
                if (dimension < 0 || dimension > budget.Limits.MaxArrayLength) throw Invalid();
                dimensions[index] = dimension; empty |= dimension == 0;
                if (dimension != 0)
                {
                    if (length > budget.Limits.MaxArrayLength / (long)dimension) throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The JSON matrix exceeds its shape limit.");
                    length *= dimension;
                }
            }
            var array = ReadField(matrix["Array"], storage, UaValueRanks.OneDimension, descriptor, context, ref budget, descriptors) as Array ?? throw Invalid();
            if (array.Length != (empty ? 0 : length)) throw Invalid();
            return new UaMatrix(array, dimensions);
        }
        if (storage != UaBuiltInType.Null) return UaJsonNodeValueCodec.Read(storage, input, rank >= 1, context, budget.Limits, ref budget);
        if (descriptor == null || descriptors == null) throw Invalid();
        if (input == null) return null;
        if (rank == UaValueRanks.Scalar) return ReadStructure(input, descriptor, descriptors, context, ref budget);
        if (input is not JsonArray values) throw Invalid();
        budget.CheckArray(values.Count, IntPtr.Size); budget.EnterStructure();
        try
        {
            var result = new UaStructureValue?[values.Count];
            for (var index = 0; index < result.Length; index++)
                result[index] = values[index] == null ? null : ReadStructure(values[index], descriptor, descriptors, context, ref budget);
            return result;
        }
        finally { budget.ExitStructure(); }
    }

    /// <summary>JSON对象形状错误统一为类型不匹配，失败时调用方节点尚未收到任何更新。</summary>
    private static UaException Invalid() => new(UaStatusCodes.BadTypeMismatch, "The JSON node does not match its declared UA model.");
}
