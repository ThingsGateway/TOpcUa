using System;

namespace TGateway.OpcUa;

/// <summary>
/// 为通知、缓存与重传建立独占值快照并按内容比较，原有记录的引用相等语义保持独立。
/// </summary>
public static partial class UaValueOperations
{
    /// <summary>
    /// 托管对象头、数组头和对齐按八字节运行时保守计量，三十二位进程可安全高估。
    /// </summary>
    private const int RetainedObjectHeaderBytes = 16, RetainedArrayHeaderBytes = 24, RetainedAlignment = 8;

    /// <summary>
    /// 对象和数组占用向上对齐，配额计量包含尾部填充。
    /// </summary>
    private static long AlignRetainedBytes(long bytes) => (bytes + RetainedAlignment - 1) & -RetainedAlignment;

    /// <summary>
    /// 数组按真实 CLR 元素宽度计量，嵌套引用由源生成分派另行累计。
    /// </summary>
    internal static long ArrayRetainedBytes(int length, int elementSize) => AlignRetainedBytes(RetainedArrayHeaderBytes + (long)length * elementSize);

    /// <summary>
    /// 文本包含长度、终止符及 UTF-16 正文；共享引用可重复计入，使预算保持保守。
    /// </summary>
    private static long ReferencedBytes(string? value) => value == null ? 0
        : AlignRetainedBytes(RetainedObjectHeaderBytes + sizeof(int) + ((long)value.Length + 1) * sizeof(char));

    /// <summary>
    /// 二进制正文以独占数组容量计量，空引用不占用容器。
    /// </summary>
    private static long ReferencedBytes(byte[]? value) => value == null ? 0 : ArrayRetainedBytes(value.Length, sizeof(byte));

    /// <summary>
    /// 节点标识的结构本体已由外层计入，仅累计字符串、GUID 装箱或只读字节身份。
    /// </summary>
    private static long ReferencedBytes(UaNodeId value) => value.Kind switch
    {
        0 => 0,
        1 => ReferencedBytes(value.StringIdentifier),
        2 => AlignRetainedBytes(RetainedObjectHeaderBytes + System.Runtime.CompilerServices.Unsafe.SizeOf<Guid>()),
        _ => ArrayRetainedBytes(value.OpaqueIdentifier.Length, sizeof(byte))
    };

    /// <summary>
    /// 扩展标识同时保留节点身份和可选命名空间 URI。
    /// </summary>
    private static long ReferencedBytes(UaExpandedNodeId value) => ReferencedBytes(value.NodeId) + ReferencedBytes(value.NamespaceUri);

    /// <summary>
    /// 限定名的数值命名空间内联，只有名称文本需要单独计量。
    /// </summary>
    private static long ReferencedBytes(UaQualifiedName value) => ReferencedBytes(value.Name);

    /// <summary>
    /// 本地化文本的正文和语言标签分别属于可达对象图。
    /// </summary>
    private static long ReferencedBytes(UaLocalizedText value) => ReferencedBytes(value.Text) + ReferencedBytes(value.Locale);

    /// <summary>
    /// 扩展对象保留编码身份与原始正文；延后载体按自身字段和底层整帧容量计量。
    /// </summary>
    private static long ReferencedBytes(UaExtensionObject value) => ReferencedBytes(value.EncodingId)
        + (value.DeferredBody is { } body
            ? body.RetainedBytes
            : ReferencedBytes(value.Body));

    /// <summary>
    /// 数据值本体由外层计入，只有存在的 Variant 继续展开其引用。
    /// </summary>
    private static long ReferencedBytes(UaDataValue value) => value.Value is { } variant ? RetainedBytes(variant) : 0;

    /// <summary>
    /// 已解码诊断链无循环，计入五个数值、共享存在位、两个引用及各层补充文本。
    /// </summary>
    private static long ReferencedBytes(UaDiagnosticInfo? value) => value == null ? 0
        : AlignRetainedBytes(RetainedObjectHeaderBytes + 5 * sizeof(int) + sizeof(byte) + 2 * IntPtr.Size)
            + ReferencedBytes(value.AdditionalInfo) + ReferencedBytes(value.InnerDiagnosticInfo);

    /// <summary>
    /// 复制所有可变数组和嵌套正文；字符串与自身不可变的节点标识可安全复用。
    /// </summary>
    public static UaVariant Clone(UaVariant value, UaEncodingLimits? limits = null)
    {
        var context = new UaValueOperationContext(limits);
        return CloneVariant(ref context, value);
    }

    /// <summary>
    /// 值正文与元数据同时保留，缺失 Variant 不会被转换为存在的空 Variant。
    /// </summary>
    public static UaDataValue Clone(UaDataValue value, UaEncodingLimits? limits = null)
    {
        var context = new UaValueOperationContext(limits);
        return CloneDataValue(ref context, value);
    }

    /// <summary>采样元数据不变时完整校验当前值，平坦正文相同才复用已有快照；可能入队的新通知仍取得独立正文。</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    internal static UaDataValue CloneForComparison(UaDataValue value, UaDataValue? previous)
    {
        if (value.Value is not { } current || !current.IsArray && current.Type != UaBuiltInType.ByteString)
            return Clone(value);
        if (previous is not { } prior || value.StatusCode != prior.StatusCode
            || value.SourceTimestamp != prior.SourceTimestamp || value.SourcePicoseconds != prior.SourcePicoseconds
            || prior.Value is not { } baseline)
            return Clone(value);
        return value with { Value = CloneComparedVariant(current, baseline) };
    }

    /// <summary>候选正文沿用DataValue与Variant的两层深度和一次预算，普通标量不进入此慢路径。</summary>
    private static UaVariant CloneComparedVariant(UaVariant value, UaVariant previous)
    {
        var context = new UaValueOperationContext();
        context.EnterStructure();
        try
        {
            context.EnterStructure();
            try
            {
                ValidateVariant(value, context.Limits);
                return CloneComparedBody(ref context, value, previous);
            }
            finally { context.ExitStructure(); }
        }
        finally { context.ExitStructure(); }
    }

    /// <summary>
    /// 比较类型、标量或数组形状及完整内容，浮点遵循数值相等语义，空引用与空数组分别保留。
    /// </summary>
    public static bool ContentEquals(UaVariant left, UaVariant right, UaEncodingLimits? limits = null)
    {
        var context = new UaValueOperationContext(limits);
        return EqualVariant(ref context, left, right);
    }

    /// <summary>
    /// 比较完整品质、双时标、皮秒和递归值内容，不使用数组引用决定是否相同。
    /// </summary>
    public static bool ContentEquals(UaDataValue left, UaDataValue right, UaEncodingLimits? limits = null)
    {
        var context = new UaValueOperationContext(limits);
        return EqualDataValue(ref context, left, right);
    }

    /// <summary>
    /// 生成模型中的 Variant 与外层结构共用配额，复制数组、矩阵维度和完整嵌套包装。
    /// </summary>
    public static UaVariant Clone(ref UaValueOperationContext context, UaVariant value) => CloneVariant(ref context, value);

    /// <summary>
    /// 生成模型的数据值复制保留缺失状态、品质、双时标及皮秒，递归不重置预算。
    /// </summary>
    public static UaDataValue Clone(ref UaValueOperationContext context, UaDataValue value) => CloneDataValue(ref context, value);

    /// <summary>
    /// 结构字段的 ByteString 保持 null 与空的区别，非空正文获得独立所有权。
    /// </summary>
    public static byte[]? Clone(ref UaValueOperationContext context, byte[]? value) => CloneByteString(ref context, value);

    /// <summary>
    /// 未知扩展正文只复制原文和身份，不解析或重新编码厂商负载。
    /// </summary>
    public static UaExtensionObject Clone(ref UaValueOperationContext context, UaExtensionObject value) => CloneExtension(ref context, value);

    /// <summary>
    /// 嵌套诊断与外层生成结构共用深度，复制所有存在元数据和完整错误链。
    /// </summary>
    public static UaDiagnosticInfo? Clone(ref UaValueOperationContext context, UaDiagnosticInfo? value) => CloneDiagnostic(ref context, value);

    /// <summary>
    /// 结构中的 Variant 按数值、形状及完整内容比较，不以正文数组引用判断相等。
    /// </summary>
    public static bool ContentEquals(ref UaValueOperationContext context, UaVariant left, UaVariant right) => EqualVariant(ref context, left, right);

    /// <summary>
    /// 结构中的 DataValue 比较全部品质和时标存在状态，并保持外层资源预算。
    /// </summary>
    public static bool ContentEquals(ref UaValueOperationContext context, UaDataValue left, UaDataValue right) => EqualDataValue(ref context, left, right);

    /// <summary>
    /// ByteString 先检查双方长度再比较内容，空引用不能等同于空数组。
    /// </summary>
    public static bool ContentEquals(ref UaValueOperationContext context, byte[]? left, byte[]? right) => EqualByteString(ref context, left, right);

    /// <summary>
    /// 扩展值的编码身份、编码种类及原始正文全部参与比较。
    /// </summary>
    public static bool ContentEquals(ref UaValueOperationContext context, UaExtensionObject left, UaExtensionObject right) => EqualExtension(ref context, left, right);

    /// <summary>
    /// 诊断链逐层比较可空元数据，不使用对象记录的引用相等快捷方式。
    /// </summary>
    public static bool ContentEquals(ref UaValueOperationContext context, UaDiagnosticInfo? left, UaDiagnosticInfo? right) => EqualDiagnostic(ref context, left, right);

    /// <summary>
    /// 每层静态分派先检查预算与存储；矩阵形状错误在任何复制发生前失败。
    /// </summary>
    private static UaVariant CloneVariant(ref UaValueOperationContext context, UaVariant value)
    {
        context.EnterStructure();
        try
        {
            ValidateVariant(value, context.Limits);
            return CloneBody(ref context, value);
        }
        finally
        {
            context.ExitStructure();
        }
    }

    /// <summary>
    /// 元数据在记录复制中保持原值，仅递归替换存在的可变正文。
    /// </summary>
    private static UaDataValue CloneDataValue(ref UaValueOperationContext context, UaDataValue value)
    {
        context.EnterStructure();
        try
        {
            return value.Value is { } variant ? value with { Value = CloneVariant(ref context, variant) } : value;
        }
        finally
        {
            context.ExitStructure();
        }
    }

    /// <summary>
    /// 允许尽早发现类型或形状差异；真正遍历前分别检查两侧的资源边界。
    /// </summary>
    private static bool EqualVariant(ref UaValueOperationContext context, UaVariant left, UaVariant right)
    {
        context.EnterStructure();
        try
        {
            if (left.Type != right.Type || left.IsArray != right.IsArray)
                return false;
            ValidateVariant(left, context.Limits);
            ValidateVariant(right, context.Limits);
            if (left.Dimensions != null)
                context.CheckArray(left.Dimensions.Length, sizeof(int));
            if (right.Dimensions != null)
                context.CheckArray(right.Dimensions.Length, sizeof(int));
            return EqualDimensions(left.Dimensions, right.Dimensions) && EqualBody(ref context, left, right);
        }
        finally
        {
            context.ExitStructure();
        }
    }

    /// <summary>
    /// 数据变化消费者可单独比较 Variant；此入口严格比较全部 DataValue 元数据和存在状态。
    /// </summary>
    private static bool EqualDataValue(ref UaValueOperationContext context, UaDataValue left, UaDataValue right)
    {
        context.EnterStructure();
        try
        {
            if (left.StatusCode != right.StatusCode || left.SourceTimestamp != right.SourceTimestamp
            || left.ServerTimestamp != right.ServerTimestamp || left.SourcePicoseconds != right.SourcePicoseconds
            || left.ServerPicoseconds != right.ServerPicoseconds || left.Value.HasValue != right.Value.HasValue)
                return false;
            return left.Value is not { } value || EqualVariant(ref context, value, right.Value!.Value);
        }
        finally
        {
            context.ExitStructure();
        }
    }

    /// <summary>
    /// 维度按内容比较但保留缺失与显式数组的区别，不让扁平数组冒充矩阵。
    /// </summary>
    private static bool EqualDimensions(int[]? left, int[]? right)
    {
        return ReferenceEquals(left, right) || left != null && right != null && left.AsSpan().SequenceEqual(right);
    }

    /// <summary>
    /// 数组和每个二进制字段分别有界，递归共享深度；编码消息总字节预算仍由实际编码器负责。
    /// </summary>
    private static void ValidateVariant(UaVariant value, UaEncodingLimits limits)
    {
        if (!UaVariantCodec.HasValidStorage(value))
            throw new UaException(UaStatusCodes.BadTypeMismatch, "The Variant storage does not match its declared type.");
        if (value.IsArray && value.Value is Array array && array.Length > limits.MaxArrayLength)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The value snapshot array exceeds its element limit.");
        if (value.Dimensions != null)
        {
            if (value.Dimensions.Length > limits.MaxArrayLength)
                throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The value snapshot dimensions exceed their element limit.");
            UaBinaryWriter.ValidateDimensions(value);
        }
    }

    /// <summary>
    /// 零长度数组可复用共享空存储，非空正文逐字节复制；空引用始终保持为空。
    /// </summary>
    private static byte[]? CloneByteString(ref UaValueOperationContext context, byte[]? value)
    {
        if (value != null)
            context.CheckByteString(value.Length);
        return value?.AsSpan().ToArray();
    }

    /// <summary>
    /// 二进制内容比较不能把空引用折叠为空数组，字段长度预算在扫描前校验。
    /// </summary>
    private static bool EqualByteString(ref UaValueOperationContext context, byte[]? left, byte[]? right)
    {
        if (left != null)
            context.CheckByteString(left.Length);
        if (right != null)
            context.CheckByteString(right.Length);
        return ReferenceEquals(left, right) || left != null && right != null && left.AsSpan().SequenceEqual(right);
    }

    /// <summary>
    /// 未知Binary、XML或JSON扩展正文只复制原文，不解析、转换或丢弃厂商编码身份。
    /// </summary>
    private static UaExtensionObject CloneExtension(ref UaValueOperationContext context, UaExtensionObject value)
    {
        if (value.EncodedBody is not { } body)
            return value;
        context.CheckByteString(body.Length);
        return value with { Body = body.ToArray() };
    }

    /// <summary>
    /// 编码节点、正文格式与正文内容共同决定扩展值是否相同。
    /// </summary>
    private static bool EqualExtension(ref UaValueOperationContext context, UaExtensionObject left, UaExtensionObject right)
    {
        if (left.EncodingId != right.EncodingId || left.Encoding != right.Encoding)
            return false;
        var first = left.EncodedBody;
        var second = right.EncodedBody;
        if (first.HasValue) context.CheckByteString(first.Value.Length);
        if (second.HasValue) context.CheckByteString(second.Value.Length);
        return first.HasValue && second.HasValue
            ? first.Value.Span.SequenceEqual(second.Value.Span)
            : first.HasValue == second.HasValue;
    }

    /// <summary>
    /// 诊断对象虽然只提供 init 属性，快照仍创建独立节点并复制完整嵌套链。
    /// </summary>
    private static UaDiagnosticInfo? CloneDiagnostic(ref UaValueOperationContext context, UaDiagnosticInfo? value)
    {
        if (value == null)
            return null;
        context.EnterStructure();
        try
        {
            context.Claim(64);
            return new UaDiagnosticInfo
            {
                SymbolicId = value.SymbolicId,
                NamespaceUri = value.NamespaceUri,
                LocalizedText = value.LocalizedText,
                Locale = value.Locale,
                AdditionalInfo = value.AdditionalInfo,
                InnerStatusCode = value.InnerStatusCode,
                InnerDiagnosticInfo = CloneDiagnostic(ref context, value.InnerDiagnosticInfo)
            };
        }
        finally
        {
            context.ExitStructure();
        }
    }

    /// <summary>
    /// 诊断的空节点、各存在位和深层字段分别比较，不按对象引用或仅错误码判断。
    /// </summary>
    private static bool EqualDiagnostic(ref UaValueOperationContext context, UaDiagnosticInfo? left, UaDiagnosticInfo? right)
    {
        if (left == null || right == null)
            return ReferenceEquals(left, right);
        context.EnterStructure();
        try
        {
            context.Claim(64);
            return left.SymbolicId == right.SymbolicId && left.NamespaceUri == right.NamespaceUri
                && left.LocalizedText == right.LocalizedText && left.Locale == right.Locale
                && left.AdditionalInfo == right.AdditionalInfo && left.InnerStatusCode == right.InnerStatusCode
                && EqualDiagnostic(ref context, left.InnerDiagnosticInfo, right.InnerDiagnosticInfo);
        }
        finally
        {
            context.ExitStructure();
        }
    }
}
