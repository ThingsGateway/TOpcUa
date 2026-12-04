namespace TGateway.OpcUa.Generators;

/// <summary>
/// 内置值的静态编译期映射，不进入运行时程序集。
/// </summary>
internal sealed class BuiltInMapping
{
    /// <summary>
    /// 生成字段使用的 CLR 类型名。
    /// </summary>
    internal readonly string ClrType;

    /// <summary>
    /// Binary 编解码器方法名后缀。
    /// </summary>
    internal readonly string Suffix;

    /// <summary>
    /// 单个值所需的最短线字节数。
    /// </summary>
    internal readonly int MinimumSize;

    /// <summary>
    /// 保存只读映射，避免生成时猜测运行时类型。
    /// </summary>
    internal BuiltInMapping(string clrType, string suffix, int minimumSize)
    {
        ClrType = clrType;
        Suffix = suffix;
        MinimumSize = minimumSize;
    }
}
