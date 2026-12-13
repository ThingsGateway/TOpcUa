using System;
using System.Buffers;
using System.Text;
using System.Text.Json;

namespace TOpcUa;

/// <summary>
/// 以池化成员索引检查全部对象的字段唯一性，未知正文也不能绕过Part 6重复字段规则。
/// </summary>
internal ref struct UaJsonSyntaxValidator
{
    /// <summary>
    /// 小消息的索引起点，容量只随同时存活的对象成员增长。
    /// </summary>
    private const int InitialCapacity = 16;

    /// <summary>
    /// 常规字段名在栈上解转义，较长名称使用本次调用独占的池租约。
    /// </summary>
    private const int StackCharacters = 256;

    /// <summary>
    /// 常规嵌套深度的对象链表头不产生托管数组。
    /// </summary>
    private const int StackDepth = 128;

    /// <summary>
    /// 字段名哈希的起始值，碰撞仍以完整Unicode名称确认。
    /// </summary>
    private const uint HashBasis = 2166136261u;

    /// <summary>
    /// 字段名哈希的逐字符混合因子，不作为名称相等性的依据。
    /// </summary>
    private const uint HashPrime = 16777619u;

    /// <summary>
    /// 成员仅保留原始输入的偏移，验证结束前不复制未知正文。
    /// </summary>
    private readonly ReadOnlySpan<byte> _input;

    /// <summary>
    /// 哈希桶保存成员索引，负值表示空桶。
    /// </summary>
    private int[] _buckets;

    /// <summary>
    /// 成员同时连接哈希桶与所属对象，对象结束即回收其槽位。
    /// </summary>
    private UaJsonMember[] _members;

    /// <summary>
    /// 尚未使用的高水位，仅在并存成员增加时推进。
    /// </summary>
    private int _next;

    /// <summary>
    /// 已结束对象释放的槽位可由数组中的下一个对象复用。
    /// </summary>
    private int _free;

    /// <summary>
    /// 为一条消息租借短寿命索引，所有租约都在验证的finally中归还。
    /// </summary>
    private UaJsonSyntaxValidator(ReadOnlySpan<byte> input)
    {
        _input = input;
        _buckets = ArrayPool<int>.Shared.Rent(InitialCapacity);
        _members = ArrayPool<UaJsonMember>.Shared.Rent(InitialCapacity);
        _buckets.AsSpan().Fill(-1);
        _members.AsSpan().Clear();
        _next = 0;
        _free = -1;
    }

    /// <summary>
    /// 原始词法器统一校验语法和深度，成员表只占用当前对象链仍需比较的名称。
    /// </summary>
    internal static void Validate(ReadOnlySpan<byte> input, UaEncodingLimits limits, int outerDepth = 0)
    {
        if (input.Length > limits.MaxMessageLength || outerDepth >= limits.MaxDepth)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The JSON input exceeds its byte or depth limit.");
        var depthLimit = limits.MaxDepth - outerDepth;
        var frameCount = Math.Min(depthLimit, input.Length);
        int[]? rented = null;
        Span<int> heads = frameCount <= StackDepth ? stackalloc int[StackDepth] : rented = ArrayPool<int>.Shared.Rent(frameCount);
        var validator = new UaJsonSyntaxValidator(input);
        try
        {
            var reader = new Utf8JsonReader(input, new JsonReaderOptions { MaxDepth = int.MaxValue });
            while (reader.Read())
            {
                if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray && reader.CurrentDepth >= depthLimit)
                    throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The JSON input exceeds its nesting limit.");
                if (reader.TokenType == JsonTokenType.StartObject)
                    heads[reader.CurrentDepth] = -1;
                else if (reader.TokenType == JsonTokenType.EndObject)
                    validator.ReleaseObject(heads[reader.CurrentDepth]);
                else if (reader.TokenType == JsonTokenType.PropertyName)
                    validator.AddProperty(ref reader, ref heads[reader.CurrentDepth - 1], reader.CurrentDepth);
            }
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or DecoderFallbackException)
        {
            throw new UaException(UaStatusCodes.BadDecodingError, "The JSON input contains invalid syntax, Unicode, or nesting.", exception);
        }
        finally
        {
            ArrayPool<int>.Shared.Return(validator._buckets);
            ArrayPool<UaJsonMember>.Shared.Return(validator._members);
            if (rented != null)
                ArrayPool<int>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// 相同深度的对象不会同时打开，深度与完整名称共同决定当前活动字段身份。
    /// </summary>
    private void AddProperty(ref Utf8JsonReader reader, ref int head, int scope)
    {
        char[]? rented = null;
        Span<char> buffer = reader.ValueSpan.Length <= StackCharacters ? stackalloc char[StackCharacters]
            : rented = ArrayPool<char>.Shared.Rent(reader.ValueSpan.Length);
        try
        {
            var name = buffer[..reader.CopyString(buffer)];
            var hash = HashBasis;
            foreach (var character in name)
                hash = unchecked((hash ^ character) * HashPrime);
            var bucket = (int)(hash % (uint)_buckets.Length);
            for (var index = _buckets[bucket]; index >= 0; index = _members[index].NextHash)
            {
                ref var member = ref _members[index];
                if (member.Scope == scope && member.Hash == hash && SameName(member, name))
                    throw new UaException(UaStatusCodes.BadDecodingError, "A JSON object contains a duplicate field.");
            }
            if (_free < 0 && _next == _members.Length)
            {
                Grow();
                bucket = (int)(hash % (uint)_buckets.Length);
            }
            int slot;
            if (_free >= 0)
            {
                slot = _free;
                _free = _members[slot].NextScope;
            }
            else
                slot = _next++;
            _members[slot] = new UaJsonMember
            {
                Hash = hash,
                Scope = scope,
                Offset = (int)reader.TokenStartIndex,
                Length = reader.ValueSpan.Length + 2,
                NextHash = _buckets[bucket],
                NextScope = head
            };
            _buckets[bucket] = slot;
            head = slot;
        }
        finally
        {
            if (rented != null)
                ArrayPool<char>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// 哈希命中后重新解转义原名称，保证转义别名被拒绝而真实哈希碰撞仍可并存。
    /// </summary>
    private readonly bool SameName(UaJsonMember member, ReadOnlySpan<char> name)
    {
        var previous = new Utf8JsonReader(_input.Slice(member.Offset, member.Length));
        previous.Read();
        char[]? rented = null;
        Span<char> buffer = member.Length <= StackCharacters ? stackalloc char[StackCharacters]
            : rented = ArrayPool<char>.Shared.Rent(member.Length);
        try
        {
            return name.SequenceEqual(buffer[..previous.CopyString(buffer)]);
        }
        finally
        {
            if (rented != null)
                ArrayPool<char>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// 对象退出时只移除其成员，不扫描整张表，也不保留数组中已经结束的对象。
    /// </summary>
    private void ReleaseObject(int head)
    {
        while (head >= 0)
        {
            var member = _members[head];
            var bucket = (int)(member.Hash % (uint)_buckets.Length);
            var previous = -1;
            var index = _buckets[bucket];
            while (index != head)
            {
                previous = index;
                index = _members[index].NextHash;
            }
            if (previous < 0)
                _buckets[bucket] = member.NextHash;
            else
                _members[previous].NextHash = member.NextHash;
            _members[head].Scope = 0;
            _members[head].NextScope = _free;
            _free = head;
            head = member.NextScope;
        }
    }

    /// <summary>
    /// 活动成员超过容量时成倍扩展并重建桶，已回收槽位不重新加入索引。
    /// </summary>
    private void Grow()
    {
        var members = ArrayPool<UaJsonMember>.Shared.Rent(checked(_members.Length * 2));
        var buckets = ArrayPool<int>.Shared.Rent(members.Length);
        members.AsSpan().Clear();
        buckets.AsSpan().Fill(-1);
        _members.AsSpan(0, _next).CopyTo(members);
        for (var index = 0; index < _next; index++)
        {
            if (members[index].Scope == 0)
                continue;
            var bucket = (int)(members[index].Hash % (uint)buckets.Length);
            members[index].NextHash = buckets[bucket];
            buckets[bucket] = index;
        }
        ArrayPool<UaJsonMember>.Shared.Return(_members);
        ArrayPool<int>.Shared.Return(_buckets);
        _members = members;
        _buckets = buckets;
    }

    /// <summary>
    /// 无引用的短期字段记录，同时支持哈希碰撞链和对象释放链。
    /// </summary>
    private struct UaJsonMember
    {
        /// <summary>
        /// 解转义名称的哈希，只用于定位候选。
        /// </summary>
        internal uint Hash;

        /// <summary>
        /// 活动对象的深度，零表示槽位已回收。
        /// </summary>
        internal int Scope;

        /// <summary>
        /// 包含引号的名称在原始UTF8消息中的起点。
        /// </summary>
        internal int Offset;

        /// <summary>
        /// 原始名称连同引号的字节数。
        /// </summary>
        internal int Length;

        /// <summary>
        /// 同桶的下一个活动成员，负值结束。
        /// </summary>
        internal int NextHash;

        /// <summary>
        /// 同对象的前一个成员，回收后改为自由槽位链。
        /// </summary>
        internal int NextScope;
    }
}
