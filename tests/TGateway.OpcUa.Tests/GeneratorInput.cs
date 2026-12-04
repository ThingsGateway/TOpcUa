using System.Threading;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace TGateway.OpcUa.Tests;

/// <summary>
/// 为真实 Roslyn 驱动提供内存 AdditionalFile，不依赖临时磁盘文件或生成器内部测试入口。
/// </summary>
internal sealed class GeneratorInput : AdditionalText
{
    /// <summary>
    /// 当前测试明确声明的生成输入身份。
    /// </summary>
    public override string Path { get; }

    /// <summary>
    /// Roslyn 驱动在整个本次运行内读取同一个不可变快照。
    /// </summary>
    private readonly SourceText _text;

    /// <summary>
    /// 输入名称决定增量管线，内容保留 XML 原始语法以测试非法声明诊断。
    /// </summary>
    internal GeneratorInput(string path, string text)
    {
        Path = path;
        _text = SourceText.From(text);
    }

    /// <summary>
    /// 读取前响应取消，正常运行返回稳定的内存快照。
    /// </summary>
    public override SourceText GetText(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return _text;
    }
}
