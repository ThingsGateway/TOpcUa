using System;
using System.Collections.Generic;
using System.Text;

namespace TGateway.OpcUa;

/// <summary>
/// 事件 LIKE 模式的静态令牌计划，文字模式在安装过滤器时编译，不使用正则或运行时代码生成。
/// </summary>
internal sealed class UaLikePattern
{
    /// <summary>
    /// 固定令牌不借用调用方的模式文本或可变集合。
    /// </summary>
    private readonly UaLikeToken[] _tokens;

    /// <summary>
    /// 仅在完整语法验证成功后发布计划。
    /// </summary>
    private UaLikePattern(UaLikeToken[] tokens) => _tokens = tokens;

    /// <summary>包含固定令牌和各字符范围的保守数组开销，供历史游标准入使用。</summary>
    internal long RetainedBytes
    {
        get
        {
            long bytes = 48L + (long)_tokens.Length * System.Runtime.CompilerServices.Unsafe.SizeOf<UaLikeToken>();
            foreach (var token in _tokens)
                if (token.Ranges is { } ranges) bytes = checked(bytes + 24L + (long)ranges.Length * sizeof(int) * 2);
            return bytes;
        }
    }

    /// <summary>
    /// 解析 Unicode 标量、通配符、转义和字符范围，非法反向范围及未闭合集合均失败。
    /// </summary>
    internal static bool TryCompile(string text, ref int budget, out UaLikePattern? pattern)
    {
        pattern = null;
        if (text.Length > budget)
        {
            budget = 0;
            return false;
        }
        budget -= text.Length;
        var tokens = new List<UaLikeToken>();
        var position = 0;
        while (position < text.Length)
        {
            var character = text[position];
            if (character is '%' or '_')
            {
                position++;
                if (character != '%' || tokens.Count == 0 || tokens[^1].Kind != '%')
                    tokens.Add(new UaLikeToken(character));
                continue;
            }
            if (character == '[')
            {
                position++;
                var negate = position < text.Length && text[position] == '^';
                if (negate)
                    position++;
                var ranges = new List<UaLikeRange>();
                while (position < text.Length && text[position] != ']')
                {
                    if (text[position] == '^' || !ReadLiteral(text, ref position, out var lower))
                        return false;
                    var upper = lower;
                    if (position < text.Length && text[position] == '-')
                    {
                        position++;
                        if (position == text.Length || text[position] == ']' || !ReadLiteral(text, ref position, out upper) || upper < lower)
                            return false;
                    }
                    ranges.Add(new UaLikeRange(lower, upper));
                }
                if (position == text.Length || ranges.Count == 0)
                    return false;
                position++;
                tokens.Add(new UaLikeToken('[', Negated: negate, Ranges: ranges.ToArray()));
                continue;
            }
            if (!ReadLiteral(text, ref position, out var scalar))
                return false;
            tokens.Add(new UaLikeToken(Scalar: scalar));
        }
        pattern = new UaLikePattern(tokens.ToArray());
        return true;
    }

    /// <summary>
    /// 反斜杠只转义一个完整标量，不接受结尾反斜杠或孤立代理项。
    /// </summary>
    private static bool ReadLiteral(string text, ref int position, out int scalar)
    {
        scalar = 0;
        if (text[position] == '\\' && ++position == text.Length)
            return false;
        if (!Rune.TryGetRuneAt(text, position, out var rune))
            return false;
        position += rune.Utf16SequenceLength;
        scalar = rune.Value;
        return true;
    }

    /// <summary>
    /// 百分号只保留最近回退点，所有比较和范围检查共享过滤器的剩余工作预算，避免恶意模式长时间占锁。
    /// </summary>
    internal bool? Matches(string text, ref int budget)
    {
        var input = 0;
        var token = 0;
        var wildcard = -1;
        var retry = 0;
        while (input < text.Length)
        {
            if (--budget < 0)
                return null;
            if (token < _tokens.Length && _tokens[token].Kind == '%')
            {
                wildcard = ++token;
                retry = input;
                continue;
            }
            if (!Rune.TryGetRuneAt(text, input, out var actual))
                return false;
            var matched = false;
            if (token < _tokens.Length)
            {
                var expected = _tokens[token];
                matched = expected.Kind == '_' || expected.Kind == default && expected.Scalar == actual.Value;
                if (expected.Kind == '[')
                {
                    foreach (var range in expected.Ranges!)
                    {
                        if (--budget < 0)
                            return null;
                        matched |= range.Lower <= actual.Value && actual.Value <= range.Upper;
                    }
                    matched ^= expected.Negated;
                }
            }
            if (matched)
            {
                input += actual.Utf16SequenceLength;
                token++;
                continue;
            }
            if (wildcard < 0 || !Rune.TryGetRuneAt(text, retry, out var previous))
                return false;
            retry += previous.Utf16SequenceLength;
            input = retry;
            token = wildcard;
        }
        while (token < _tokens.Length && _tokens[token].Kind == '%')
            token++;
        return token == _tokens.Length;
    }
}

/// <summary>
/// 一个 LIKE 令牌承载普通标量、通配符或字符范围集合，只有集合令牌拥有范围数组。
/// </summary>
internal readonly record struct UaLikeToken(char Kind = default, int Scalar = 0, bool Negated = false, UaLikeRange[]? Ranges = null);

/// <summary>
/// 包含两端的 Unicode 标量范围。
/// </summary>
internal readonly record struct UaLikeRange(int Lower, int Upper);
