using System;
using System.Globalization;

namespace TGateway.OpcUa.TransportBenchmarks;

/// <summary>
/// 两套独立实现共享业务输入合同，不共享协议模型、编解码或服务器实现。
/// </summary>
internal static class TransportContract
{
    /// <summary>模型通过URI定位，客户端须读取实际NamespaceArray，不能猜测服务器索引。</summary>
    internal const string ModelUri = "urn:TGateway.OpcUa:TransportBenchmark";

    /// <summary>两个客户端采用相同应用及会话名称，避免名称长度造成不同线载荷。</summary>
    internal const string ClientUri = "urn:TGateway.OpcUa:TransportBenchmark:Client";

    /// <summary>双方服务器的应用身份一致，端点地址由父进程分配独占端口。</summary>
    internal const string ServerUri = "urn:TGateway.OpcUa:TransportBenchmark:Server";

    /// <summary>独立业务对象只包含变量引用，使完整浏览不受服务器标准图规模差异影响。</summary>
    internal const string ValuesName = "Values";

    /// <summary>方法归属独立对象，不把方法和元数据引用混入变量浏览负载。</summary>
    internal const string CalculatorName = "Calculator";

    /// <summary>双方方法采用相同字符串身份，标准类型身份继续使用各自生成常量。</summary>
    internal const string AddName = "Calculator.Add";

    /// <summary>与新运行时默认消息限额一致，完整响应不依赖无限制配置。</summary>
    internal const int MaximumMessageBytes = 64 * 1024 * 1024;

    /// <summary>双方UACP块缓冲均为64KiB，大浏览响应使用实际多块传输。</summary>
    internal const int MaximumChunkBytes = 64 * 1024;

    /// <summary>双方字段长度上限一致，单位为UTF-8字节或ByteString字节。</summary>
    internal const int MaximumFieldBytes = 16 * 1024 * 1024;

    /// <summary>双方数组解码预算一致，不能以关闭配额检查降低测量成本。</summary>
    internal const int MaximumArrayLength = 1_000_000;

    /// <summary>双方编码嵌套预算一致，普通标量负载也保留真实解码检查。</summary>
    internal const int MaximumNestingLevels = 100;

    /// <summary>两个服务端均安装一千个可读写Double变量，业务图的规模不随请求批量改变。</summary>
    internal const int VariableCount = 1000;

    /// <summary>分页浏览每页一百条，完整一次操作必须消费十页及全部续点。</summary>
    internal const uint BrowsePageSize = 100;

    /// <summary>预热执行完整业务和结果校验，初始编码、证书或连接成本不混入热服务采样。</summary>
    internal const int WarmupOperations = 64;

    /// <summary>以业务字符串命名变量，标准NodeId另由双方各自的常量目录提供。</summary>
    internal static string VariableName(int index) => "Value." + index.ToString(CultureInfo.InvariantCulture);

    /// <summary>确定性写入序列保持Double精确表示，批次中每个位置均具有独立预期值。</summary>
    internal static double Value(int iteration, int index) => (double)iteration * VariableCount + index;

    /// <summary>拒绝未实现的负载、非法批量和过小样本，避免静默降级或伪造尾延迟。</summary>
    internal static void Validate(string workload, int batchSize, int operations)
    {
        if (workload is not ("Read" or "WriteRead" or "Browse" or "BrowsePaged" or "Translate" or "RegisterRead" or "Call"))
            throw new ArgumentException("The transport workload is not supported.", nameof(workload));
        if (batchSize is not (1 or 100 or VariableCount) || operations < 1000 || operations > 100000)
            throw new ArgumentOutOfRangeException(nameof(batchSize), "Use a declared batch size and between 1000 and 100000 operations.");
        if ((workload is "Browse" or "BrowsePaged" or "Call") && batchSize != 1)
            throw new ArgumentException("Browse and Call use one complete service operation per sample.", nameof(batchSize));
    }
}
