using System;

namespace TGateway.OpcUa;

/// <summary>
/// 同步消费当前行的只读字段；索引从零开始，空引用与空数组由标记区分。
/// 字段缓冲仅在回调期间有效，需要保留整行时由消费者自行复制。
/// </summary>
public delegate void UaSequenceValueConsumer<T>(int index, bool isNull, ReadOnlySpan<T> values);
