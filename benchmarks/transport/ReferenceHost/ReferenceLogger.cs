using System;
using Microsoft.Extensions.Logging;

namespace TOpcUa.TransportBenchmarks;

/// <summary>警告和错误同步写入宿主错误流，输出携带时间、类别和原始异常。</summary>
internal sealed class ReferenceLogger : ILogger
{
    /// <summary>日志类别由官方组件提供，整个诊断器生命周期保持不变。</summary>
    private readonly string _category;

    /// <summary>每个类别单独持有标签，格式化只在异常路径发生。</summary>
    internal ReferenceLogger(string category) => _category = category;

    /// <summary>当前诊断不维护请求范围，避免将会话对象留在异步上下文。</summary>
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    /// <summary>正常信息与调试消息保持关闭，警告及错误保留官方原始语义。</summary>
    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning && logLevel != LogLevel.None;

    /// <summary>输出使用独立错误流，记录回调格式化结果和完整异常调用栈。</summary>
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel)) return;
        Console.Error.WriteLine($"{DateTime.UtcNow:O} {logLevel} {_category} [{eventId.Id}]: {formatter(state, exception)}");
        if (exception != null) Console.Error.WriteLine(exception + Environment.NewLine + exception.StackTrace);
    }
}
