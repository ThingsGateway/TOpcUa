using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

using Microsoft.CodeAnalysis;

namespace TGateway.OpcUa.Generators;

/// <summary>把明确启用的应用class投影到同批静态协议值，直接读取Roslyn确认的成员，不在运行时反射。</summary>
internal static class UaClassValueBindingEmitter
{
    /// <summary>只接受真实产品特性，用户同名特性不能改变生成合同。</summary>
    private const string DataAttribute = "TGateway.OpcUa.UaDataTypeAttribute", FieldAttribute = "TGateway.OpcUa.UaFieldAttribute";

    /// <summary>投影和绑定与原模型共享整批输出门禁，任一不可表示字段使整批产生TGUA002。</summary>
    internal static void Append(StringBuilder output, UaModelInput input, UaNodeSetModel model,
        IEnumerable<INamedTypeSymbol> declarations, HashSet<string> names)
    {
        var seen = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        foreach (var source in declarations)
        {
            if (!seen.Add(source)) continue;
            var attribute = Attribute(source, DataAttribute);
            if (!Boolean(attribute, "GenerateClassBinding") || Owner(source) != "global::" + input.Namespace + "." + input.Name) continue;
            if (source.TypeKind != TypeKind.Class) throw new InvalidOperationException("Class value bindings require a class declaration.");
            if (source.IsAbstract) continue;
            RequireAccessible(source);
            var name = Text(attribute, "Name") ?? source.Name;
            var type = model.Types.Values.Single(item => item.Name == name);
            if (type.Kind is not ("Structure" or "OptionalStructure" or "Union") || type.EncodingId == null)
                throw new InvalidOperationException("A class value binding requires a concrete structure or Union with a Binary encoding.");
            foreach (var member in new[] { "Create" + name + "ClassBinding", "Project" + name + "Class" })
                if (!names.Add(member)) throw new InvalidOperationException("Generated class binding member name collision: " + member);
            var visibility = Public(source) ? "public" : "internal";
            var original = source.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            Doc(output, "原始业务class通过显式成员投影编码为真正的ExtensionObject，返回绑定可复用，不保留业务实例。");
            output.Append("    ").Append(visibility).Append(" UaNodeValueBinding<").Append(original).Append("> Create").Append(name)
                .Append("ClassBinding() => new(").Append(name).Append("DataTypeId, (value, limits) => new(UaBuiltInType.ExtensionObject, Encode")
                .Append(name).Append("(Project").Append(name).Append("Class(value, limits), limits)));\n\n");
            Doc(output, "单次原始class投影共享深度与分配预算；调用期间宿主不得并发修改源对象。");
            output.Append("    ").Append(visibility).Append(" static ").Append(name).Append("Value Project").Append(name).Append("Class(")
                .Append(original).Append(" value, UaEncodingLimits? limits = null)\n    {\n        ArgumentNullException.ThrowIfNull(value);\n")
                .Append("        var context = new UaValueOperationContext(limits);\n        return Project").Append(name).Append("Class(ref context, value)!;\n    }\n\n");
            Doc(output, "嵌套结构只借用不可变标量和待立即编码的数组，转换数组有独占存储，循环对象按共享深度明确拒绝。");
            output.Append("    internal static ").Append(name).Append("Value? Project").Append(name).Append("Class(ref UaValueOperationContext context, ")
                .Append(original).Append("? value)\n    {\n        if (value == null) return null;\n        context.EnterStructure();\n        try\n        {\n")
                .Append("            context.Claim(").Append((64L + type.Fields.Count * 16L).ToString(CultureInfo.InvariantCulture)).Append(");\n")
                .Append("            var result = new ").Append(name).Append("Value();\n");
            string? selector = null;
            if (type.Kind == "Union")
            {
                selector = Text(attribute, "UnionSelectorMember") ?? throw new InvalidOperationException("A bound Union class requires UnionSelectorMember.");
                var control = Control(source, selector, SpecialType.System_UInt32);
                output.Append("            var selection = value.@").Append(control.Name).Append(";\n            if (selection > ")
                    .Append(type.Fields.Count.ToString(CultureInfo.InvariantCulture)).Append(") throw new UaException(UaStatusCodes.BadTypeMismatch, \"The class Union selector is invalid.\");\n")
                    .Append("            result.Selection = (").Append(name).Append("Selection)selection;\n");
            }
            var members = Members(source).ToDictionary(item => Text(Attribute(item, FieldAttribute), "Name") ?? item.Name, StringComparer.Ordinal);
            for (var index = 0; index < type.Fields.Count; index++)
            {
                var field = type.Fields[index];
                if (!members.TryGetValue(field.Name, out var member))
                    throw new InvalidOperationException("A class binding cannot project a field declared only in an external base model: " + field.Name);
                Readable(member);
                var metadata = Attribute(member, FieldAttribute);
                var clr = member is IFieldSymbol variable ? variable.Type : ((IPropertySymbol)member).Type;
                var nullable = clr is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T };
                var storage = nullable ? ((INamedTypeSymbol)clr).TypeArguments[0] : clr;
                var local = "field" + index.ToString(CultureInfo.InvariantCulture);
                var presence = Text(metadata, "PresenceMember");
                if (presence != null && !field.IsOptional) throw new InvalidOperationException("PresenceMember requires an optional UA field.");
                var readBefore = field.IsOptional && nullable && presence == null && selector == null;
                if (readBefore) output.Append("            var ").Append(local).Append(" = value.@").Append(member.Name).Append(";\n");
                var condition = selector != null ? "selection == " + (index + 1).ToString(CultureInfo.InvariantCulture) : field.IsOptional
                    ? presence != null ? "value.@" + Control(source, presence, SpecialType.System_Boolean).Name : nullable ? local + ".HasValue" : "true" : "true";
                output.Append("            if (").Append(condition).Append(")\n            {\n");
                if (!readBefore) output.Append("                var ").Append(local).Append(" = value.@").Append(member.Name).Append(";\n");
                if (nullable && presence != null)
                    output.Append("                if (!").Append(local).Append(".HasValue) throw new UaException(UaStatusCodes.BadTypeMismatch, \"A present numeric class field cannot be null.\");\n");
                var expression = nullable ? local + ".GetValueOrDefault()" : local;
                if (field.Rank >= 1 && storage is IArrayTypeSymbol array)
                    Array(output, field, array, expression, index);
                else
                    output.Append("                result.@").Append(field.Name).Append(" = ").Append(Convert(storage, expression, field.AllowSubtypes)).Append(";\n");
                if (field.IsOptional) output.Append("                result.Has").Append(field.Name).Append(" = true;\n");
                output.Append("            }\n");
            }
            output.Append("            return result;\n        }\n        finally { context.ExitStructure(); }\n    }\n\n");
        }
    }

    /// <summary>普通数组直接借用到同步编码结束，枚举、结构和矩阵在检查容量之后生成准确元素存储。</summary>
    private static void Array(StringBuilder output, UaModelField field, IArrayTypeSymbol array, string expression, int index)
    {
        var complex = Attribute(array.ElementType, DataAttribute);
        if (array.Rank == 1 && complex == null)
        {
            output.Append("                result.@").Append(field.Name).Append(" = ").Append(expression).Append(";\n"); return;
        }
        var target = complex == null ? array.ElementType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)
            : Owner((INamedTypeSymbol)array.ElementType) + "." + (Text(complex, "Name") ?? array.ElementType.Name) + "Value";
        output.Append("                if (").Append(expression).Append(" != null)\n                {\n                    context.CheckArray(")
            .Append(expression).Append(".Length, IntPtr.Size);\n                    var mapped").Append(index).Append(" = new ").Append(target)
            .Append('[').Append(expression).Append(".Length];\n                    var position").Append(index).Append(" = 0;\n")
            .Append("                    foreach (var element in ").Append(expression).Append(") mapped").Append(index).Append("[position").Append(index)
            .Append("++] = ").Append(Convert(array.ElementType, "element", field.AllowSubtypes)).Append(complex != null && array.ElementType.TypeKind == TypeKind.Class ? "!" : string.Empty)
            .Append(";\n                    result.@").Append(field.Name).Append(" = ");
        if (array.Rank > 1)
            output.Append("new UaMatrix(mapped").Append(index).Append(", new int[] { ")
                .Append(string.Join(", ", Enumerable.Range(0, array.Rank).Select(dimension => expression + ".GetLength(" + dimension + ")"))).Append(" })");
        else output.Append("mapped").Append(index);
        output.Append(";\n                }\n");
    }

    /// <summary>类型由编译期特性决定，结构依赖必须同样启用绑定，不能用object或字符串隐藏不支持的成员。</summary>
    private static string Convert(ITypeSymbol type, string expression, bool subtypes)
    {
        var attribute = Attribute(type, DataAttribute);
        if (attribute == null)
        {
            var native = type.SpecialType is SpecialType.System_Boolean or SpecialType.System_SByte or SpecialType.System_Byte
                or SpecialType.System_Int16 or SpecialType.System_UInt16 or SpecialType.System_Int32 or SpecialType.System_UInt32
                or SpecialType.System_Int64 or SpecialType.System_UInt64 or SpecialType.System_Single or SpecialType.System_Double or SpecialType.System_String;
            if (native || type is IArrayTypeSymbol { Rank: 1, ElementType.SpecialType: SpecialType.System_Byte }
                || type.ToDisplayString().TrimEnd('?') is "System.DateTime" or "System.Guid" or "TGateway.OpcUa.UaMatrix"
                    or "TGateway.OpcUa.UaNodeId" or "TGateway.OpcUa.UaExpandedNodeId" or "TGateway.OpcUa.UaQualifiedName"
                    or "TGateway.OpcUa.UaLocalizedText" or "TGateway.OpcUa.UaExtensionObject" or "TGateway.OpcUa.UaDataValue"
                    or "TGateway.OpcUa.UaVariant" or "TGateway.OpcUa.UaDiagnosticInfo") return expression;
            throw new InvalidOperationException("A class binding requires an explicit statically representable field type: " + type.ToDisplayString());
        }
        var source = (INamedTypeSymbol)type; var name = Text(attribute, "Name") ?? source.Name;
        if (source.TypeKind == TypeKind.Enum)
        {
            if (Enum(attribute, "Kind") == "OptionSet") throw new InvalidOperationException("A class OptionSet value requires explicit Value and ValidBits storage.");
            return "(" + Owner(source) + "." + name + "Value)" + expression;
        }
        if (source.IsAbstract || subtypes || !Boolean(attribute, "GenerateClassBinding"))
            throw new InvalidOperationException("A nested class field requires a concrete source-generated class binding: " + source.Name);
        return Owner(source) + ".Project" + name + "Class(ref context, " + expression + ")";
    }

    /// <summary>继承字段按父声明先于本层收集，线顺序仍由已验证的共同模型决定。</summary>
    private static IEnumerable<ISymbol> Members(INamedTypeSymbol type)
    {
        if (type.BaseType is { SpecialType: not SpecialType.System_Object } parent)
            foreach (var member in Members(parent)) yield return member;
        foreach (var member in type.GetMembers())
            if (Attribute(member, FieldAttribute) != null) yield return member;
    }

    /// <summary>存在位和选择器必须是可读取的准确标量，不执行转换运算符或动态成员查找。</summary>
    private static ISymbol Control(INamedTypeSymbol type, string name, SpecialType expected)
    {
        for (var current = type; current != null; current = current.BaseType)
            foreach (var member in current.GetMembers(name))
            {
                var actual = member is IFieldSymbol field ? field.Type : (member as IPropertySymbol)?.Type;
                if (actual?.SpecialType != expected) throw new InvalidOperationException("A class binding control member has an invalid type: " + name);
                Readable(member); return member;
            }
        throw new InvalidOperationException("A class binding control member is missing: " + name);
    }

    /// <summary>生成绑定位于独立模型类中，私有或仅派生类可见的访问器不能绕过C#可见性。</summary>
    private static void Readable(ISymbol member)
    {
        if (member.IsStatic || member.DeclaredAccessibility != Accessibility.Public
            || member is IPropertySymbol property && (property.IsIndexer || property.GetMethod?.DeclaredAccessibility != Accessibility.Public))
            throw new InvalidOperationException("A class binding requires a public readable instance member: " + member.Name);
    }

    /// <summary>内部应用class可生成内部入口，私有嵌套或文件局部类型不能被独立生成文件访问。</summary>
    private static void RequireAccessible(INamedTypeSymbol type)
    {
        for (var current = type; current != null; current = current.ContainingType)
            if (current.IsFileLocal || current.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal))
                throw new InvalidOperationException("A bound class must be accessible from its generated model: " + type.Name);
    }

    /// <summary>入口公开程度不能超过源类型及其所有包含类型，避免生成不一致的可访问性。</summary>
    private static bool Public(INamedTypeSymbol type) => type.DeclaredAccessibility == Accessibility.Public
        && (type.ContainingType == null || Public(type.ContainingType));

    /// <summary>跨模型投影始终使用完整生成类名，URI绑定仍由原模型实例持有。</summary>
    private static string Owner(INamedTypeSymbol type)
    {
        var metadata = Attribute(type, DataAttribute);
        return "global::" + (Text(metadata, "ModelNamespace") ?? (type.ContainingNamespace.IsGlobalNamespace
            ? "TGateway.OpcUa.Models" : type.ContainingNamespace.ToDisplayString())) + "." + (Text(metadata, "ModelName") ?? "UaGeneratedModel");
    }

    /// <summary>只读编译期常量，不实例化特性或执行用户构造函数。</summary>
    private static AttributeData? Attribute(ISymbol symbol, string name) => symbol.GetAttributes().FirstOrDefault(item => item.AttributeClass?.ToDisplayString() == name);
    /// <summary>可选字符串未提供时返回空引用，不能把null当作字面字符串写入成员名。</summary>
    private static string? Text(AttributeData? metadata, string name) => metadata?.NamedArguments.FirstOrDefault(item => item.Key == name).Value.Value as string;
    /// <summary>绑定只有显式启用才生成，既有声明保持原本的独立协议值合同。</summary>
    private static bool Boolean(AttributeData? metadata, string name) => metadata?.NamedArguments.FirstOrDefault(item => item.Key == name).Value.Value is true;
    /// <summary>枚举特性参数从Roslyn常量反查准确成员名，不把底层整数误当文本。</summary>
    private static string? Enum(AttributeData? metadata, string name)
    {
        var value = metadata?.NamedArguments.FirstOrDefault(item => item.Key == name).Value;
        return (value?.Type as INamedTypeSymbol)?.GetMembers().OfType<IFieldSymbol>()
            .FirstOrDefault(member => member.HasConstantValue && Equals(member.ConstantValue, value?.Value))?.Name;
    }
    /// <summary>生成代码单元使用中文XML说明，描述当前所有权和预算行为。</summary>
    private static void Doc(StringBuilder output, string text) => output.Append("    /// <summary>").Append(text).Append("</summary>\n");
}
