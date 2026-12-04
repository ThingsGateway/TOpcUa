using System;
using System.Threading;
using System.Threading.Tasks;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>
/// 单次方法调用的对象身份与独占输入；异步处理完成前输入保持有效。
/// </summary>
public readonly record struct UaMethodContext
{
    /// <summary>
    /// 实际发起调用的对象或对象类型，不替换为声明方法的基类型。
    /// </summary>
    public required UaNodeId ObjectId { get; init; }

    /// <summary>
    /// 本次已经完成对象关系检查的方法节点。
    /// </summary>
    public required UaNodeId MethodId { get; init; }

    /// <summary>
    /// 按声明顺序传入的参数，省略的可选尾参数使用空 Variant 补齐。
    /// </summary>
    public required ReadOnlyMemory<UaVariant> InputArguments { get; init; }

    /// <summary>可选参数补齐前的真实输入个数，只由方法调用边界记录，未补齐时直接采用输入长度。</summary>
    internal int? SuppliedInputCount { get; init; }
    /// <summary>诊断和逐参数结果验证使用真实线上输入，不将内部补齐空值伪装成调用方提交。</summary>
    internal ReadOnlyMemory<UaVariant> SuppliedArguments => InputArguments[..(SuppliedInputCount ?? InputArguments.Length)];

    /// <summary>
    /// 线上调用已经认证的主体；宿主本地可信调用为空，不制造虚假的匿名会话。
    /// </summary>
    public UaAuthenticatedUser? User { get; init; }

    /// <summary>异步方法在提交副作用前复查原认证代次，重新激活后的同名用户也不能接管旧请求。</summary>
    internal UaAuthorizationContext? Authorization { get; init; }

    /// <summary>CreateSessionResponse中的真实SessionId；可信本地调用保持空，不使用认证令牌替代。</summary>
    public UaNodeId SessionId { get; init; }
    /// <summary>建立会话时的客户端应用名称，用于创建诊断，不从用户主体文本推测。</summary>
    public string? ClientName { get; init; }
    /// <summary>原服务请求的审计关联文本，未提供时保持空。</summary>
    public string? AuditEntryId { get; init; }

    /// <summary>具有响应后副作用的方法登记本地提交边界，可信宿主直接调用时为空。</summary>
    internal UaDeferredResponse? DeferredResponse { get; init; }
}

/// <summary>
/// 方法业务处理边界；取消令牌包含请求期限、显式 Cancel 和连接关闭。
/// </summary>
public delegate ValueTask<CallMethodResult> UaMethodHandler(UaMethodContext context, CancellationToken cancellationToken);
