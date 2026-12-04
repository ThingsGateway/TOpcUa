using System;

namespace TGateway.OpcUa;

/// <summary>
/// 保存 C# 枚举成员的协议符号和本地化文本，不改变声明的数值或位索引。
/// </summary>
[AttributeUsage(AttributeTargets.Field, AllowMultiple = false, Inherited = false)]
public sealed class UaEnumValueAttribute : Attribute
{
    /// <summary>
    /// 协议符号名，缺省使用 C# 枚举成员名称。
    /// </summary>
    public string? Name { get; set; }

    /// <summary>
    /// 显示文本，缺省和空文本分别保留。
    /// </summary>
    public string? DisplayName { get; set; }

    /// <summary>
    /// 显示文本的语言标记，独立于文本是否为空。
    /// </summary>
    public string? DisplayLocale { get; set; }

    /// <summary>
    /// 成员说明，缺省和空文本分别保留。
    /// </summary>
    public string? Description { get; set; }

    /// <summary>
    /// 说明文本的语言标记，不继承显示文本的语言。
    /// </summary>
    public string? DescriptionLocale { get; set; }
}
