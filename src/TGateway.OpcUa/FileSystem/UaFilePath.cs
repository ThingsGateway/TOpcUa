using System;
using System.IO;

namespace TGateway.OpcUa;

/// <summary>
/// 文件对象和物理provider共用的规范相对路径合同，不将UA名称当作URL解码或系统路径。
/// </summary>
internal static class UaFilePath
{
    /// <summary>
    /// 相对路径按字符数设有界上限，协议输入还受UTF-8消息预算限制。
    /// </summary>
    private const int MaximumPathLength = 4096;

    /// <summary>
    /// 保留合法Unicode名称，拒绝绝对路径、空段、点段、设备名和跨平台危险分隔符。
    /// </summary>
    internal static string Normalize(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (path.Length == 0 || path == "/") return string.Empty;
        if (path.Length > MaximumPathLength || path[0] == '/' || path.Contains('\\') || path.Contains(':'))
            throw new ArgumentException("A provider path must be a bounded relative path.", nameof(path));
        foreach (var part in path.Split('/')) ValidateName(part);
        return path;
    }

    /// <summary>
    /// 标准目录方法只接受单个直接子项名称，不能借斜杠跨目录操作。
    /// </summary>
    internal static string Child(string directory, string name)
    {
        ValidateName(name);
        return Normalize(directory.Length == 0 ? name : directory + "/" + name);
    }

    /// <summary>
    /// 获取规范路径的直接父目录，不在文件热读写路径反复拆分全部祖先。
    /// </summary>
    internal static string Parent(string path)
    {
        var split = path.LastIndexOf('/');
        return split < 0 ? string.Empty : path[..split];
    }

    /// <summary>
    /// 节点浏览名只使用直接子项名称，不向客户端暴露provider路径布局以外的物理信息。
    /// </summary>
    internal static string Name(string path) => path[(path.LastIndexOf('/') + 1)..];

    /// <summary>
    /// 路径段采用所有支持平台的共同安全子集，避免Windows尾点/空格或设备别名绕过身份互斥。
    /// </summary>
    private static void ValidateName(string name)
    {
        if (string.IsNullOrEmpty(name) || name is "." or ".." || name[^1] is '.' or ' ')
            throw new ArgumentException("A file name cannot be empty, a dot segment, or end in a dot or space.", nameof(name));
        foreach (var character in name)
            if (char.IsControl(character) || character is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|')
                throw new ArgumentException("A file name contains a reserved character.", nameof(name));
        var stem = name.AsSpan(0, name.IndexOf('.') is var dot && dot >= 0 ? dot : name.Length);
        if (stem.Equals("CON", StringComparison.OrdinalIgnoreCase) || stem.Equals("PRN", StringComparison.OrdinalIgnoreCase)
            || stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) || stem.Equals("NUL", StringComparison.OrdinalIgnoreCase)
            || stem.Length == 4 && stem[3] is >= '1' and <= '9'
                && (stem[..3].Equals("COM", StringComparison.OrdinalIgnoreCase) || stem[..3].Equals("LPT", StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("A file name cannot use a reserved device identity.", nameof(name));
    }
}
