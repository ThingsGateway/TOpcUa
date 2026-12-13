using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>保存一个订阅的创建参数与逐项结果。所有者串行调用创建、修复和退订，发布流另行保存交付游标。</summary>
public sealed class UaRecoverableSubscription
{
    /// <summary>服务端重新分配编号时使用相同的发布和采样设置。</summary>
    private readonly CreateSubscriptionRequest _settings;
    /// <summary>按原顺序借用监视定义，恢复时保留客户端句柄及过滤器。</summary>
    private readonly MonitoredItemCreateRequest[] _requests;
    /// <summary>最近一批已确定的逐项结果，拒绝项的服务端编号为零。</summary>
    private readonly (uint Id, uint Status)[] _results;
    /// <summary>本订阅在实际对端上学习到的单次操作上限。</summary>
    private int _batchSize;

    /// <summary>返回当前远端订阅编号。重建会产生另一个注册对象和新的编号。</summary>
    public uint SubscriptionId { get; }
    /// <summary>按请求位置查看当前编号和状态，补建会更新对应位置。读取各项时须与补建调用串行。</summary>
    public ReadOnlyMemory<(uint Id, uint Status)> Items => _results;
    /// <summary>可以在节点上线或对端暂时缺少资源后重新申请的项数。</summary>
    public int PendingCount { get; private set; }

    /// <summary>借用订阅设置和监视项定义，为服务端回执分配按请求位置索引的结果数组。</summary>
    private UaRecoverableSubscription(uint id, CreateSubscriptionRequest settings, MonitoredItemCreateRequest[] requests, int batchSize)
    {
        SubscriptionId = id;
        _settings = settings;
        _requests = requests;
        _batchSize = batchSize;
        _results = new (uint, uint)[requests.Length];
    }

    /// <summary>建立订阅并申请全部监视项。服务级失败撤销新订阅，逐项拒绝可从 Items 查询。</summary>
    internal static async Task<UaRecoverableSubscription> CreateAsync(IUaServiceTransport session, CreateSubscriptionRequest settings,
        MonitoredItemCreateRequest[] requests, int maximumItemsPerCall = int.MaxValue, CancellationToken cancellationToken = default)
    {
        var created = await session.CreateSubscriptionAsync(settings, cancellationToken).ConfigureAwait(false);
        RequireGood(created.ResponseHeader.ServiceResult);
        if (created.SubscriptionId == 0) throw InvalidResult();
        var registration = new UaRecoverableSubscription(created.SubscriptionId, settings, requests, maximumItemsPerCall);
        try
        {
            await registration.ApplyAsync(session, null, cancellationToken).ConfigureAwait(false);
            return registration;
        }
        catch (Exception error)
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await registration.DeleteAsync(session, cleanup.Token).ConfigureAwait(false); }
            catch (Exception cleanupError) { error.Data["UaSubscriptionCleanupError"] = cleanupError; }
            throw;
        }
    }

    /// <summary>在原会话核实编号或向新会话转移订阅。编号失效或无法转移时重放定义，权限拒绝向调用方传播。</summary>
    internal async Task<UaRecoverableSubscription> RestoreAsync(IUaServiceTransport session, bool sameSession,
        bool restartSequence, CancellationToken cancellationToken)
    {
        try
        {
            if (sameSession)
            {
                var mode = await session.SetPublishingModeAsync(new SetPublishingModeRequest
                {
                    SubscriptionIds = [SubscriptionId],
                    PublishingEnabled = _settings.PublishingEnabled
                }, cancellationToken).ConfigureAwait(false);
                RequireGood(mode.ResponseHeader.ServiceResult);
                if (mode.Results is not { Length: 1 }) throw InvalidResult();
                RequireGood(mode.Results[0]);
            }
            else
            {
                var transfer = await session.TransferSubscriptionsAsync(new TransferSubscriptionsRequest
                {
                    SubscriptionIds = [SubscriptionId],
                    SendInitialValues = false
                }, cancellationToken).ConfigureAwait(false);
                RequireGood(transfer.ResponseHeader.ServiceResult);
                if (transfer.Results is not [{ } result]) throw InvalidResult();
                RequireGood(result.StatusCode);
            }
        }
        catch (UaException error) when (error.StatusCode is UaStatusCodes.BadSubscriptionIdInvalid or UaStatusCodes.BadNoSubscription
            || !sameSession && error.StatusCode is UaStatusCodes.BadServiceUnsupported or UaStatusCodes.BadNotSupported)
        {
            return await CreateAsync(session, _settings, _requests, _batchSize, cancellationToken).ConfigureAwait(false);
        }
        if (!restartSequence) return this;

        await DeleteAsync(session, cancellationToken).ConfigureAwait(false);
        return await CreateAsync(session, _settings, _requests, _batchSize, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>仅申请上次被临时拒绝的项。已成功的批次立即记录，后续批次失败时保留这些结果。</summary>
    internal async Task RetryMissingItemsAsync(IUaServiceTransport session, CancellationToken cancellationToken)
    {
        if (PendingCount == 0) return;
        var positions = new List<int>(PendingCount);
        for (var index = 0; index < _results.Length; index++)
            if (CanRetry(_results[index].Status)) positions.Add(index);
        await ApplyAsync(session, positions, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>请求明确退订。对端已释放编号时也视为清理完成。</summary>
    internal Task DeleteAsync(IUaServiceTransport session, CancellationToken cancellationToken)
        => DeleteRemoteAsync(session, SubscriptionId, cancellationToken);

    /// <summary>对端已删除指定编号时完成退订，其他服务或逐项错误原样传播。</summary>
    internal static async Task DeleteRemoteAsync(IUaServiceTransport session, uint subscriptionId, CancellationToken cancellationToken)
    {
        var deleted = await session.DeleteSubscriptionsAsync(new DeleteSubscriptionsRequest { SubscriptionIds = [subscriptionId] }, cancellationToken).ConfigureAwait(false);
        RequireGood(deleted.ResponseHeader.ServiceResult);
        if (deleted.Results is not { Length: 1 }) throw InvalidResult();
        if (deleted.Results[0] != UaStatusCodes.BadSubscriptionIdInvalid) RequireGood(deleted.Results[0]);
    }

    /// <summary>按位置映射服务结果，只对明确的操作数拒绝缩小批次重发。</summary>
    private async Task ApplyAsync(IUaServiceTransport session, List<int>? positions, CancellationToken token)
    {
        var length = positions?.Count ?? _requests.Length;
        for (var offset = 0; offset < length;)
        {
            var count = Math.Min(_batchSize, length - offset);
            var batch = positions == null && count == length ? _requests : new MonitoredItemCreateRequest[count];
            if (!ReferenceEquals(batch, _requests))
                for (var i = 0; i < count; i++) batch[i] = _requests[positions?[offset + i] ?? offset + i];
            CreateMonitoredItemsResponse response;
            try
            {
                response = await session.CreateMonitoredItemsAsync(new CreateMonitoredItemsRequest
                {
                    SubscriptionId = SubscriptionId,
                    ItemsToCreate = batch,
                    TimestampsToReturn = TimestampsToReturn.Both
                }, token).ConfigureAwait(false);
            }
            catch (UaException ex) when (ex.IsServiceResponse && ex.StatusCode == UaStatusCodes.BadTooManyOperations && count > 1)
            {
                _batchSize = count / 2 + count % 2;
                continue;
            }
            if (response.ResponseHeader.ServiceResult == UaStatusCodes.BadTooManyOperations && count > 1)
            {
                _batchSize = count / 2 + count % 2;
                continue;
            }
            RequireGood(response.ResponseHeader.ServiceResult);
            if (response.Results?.Length != count || response.DiagnosticInfos is { Length: > 0 } diagnostics && diagnostics.Length != count)
                throw InvalidResult();
            for (var i = 0; i < count; i++)
            {
                var position = positions?[offset + i] ?? offset + i;
                var result = response.Results[i] ?? throw InvalidResult();
                var accepted = (result.StatusCode & UaStatusCodeMasks.Severity) == 0;
                if (accepted && result.MonitoredItemId == 0) throw InvalidResult();
                if (CanRetry(_results[position].Status)) PendingCount--;
                if (CanRetry(result.StatusCode)) PendingCount++;
                _results[position] = (accepted ? result.MonitoredItemId : 0, result.StatusCode);
            }
            offset += count;
        }
    }

    /// <summary>节点迟到和容量暂时不足可重试；错误过滤器、权限拒绝等需要调用方修改配置。</summary>
    private static bool CanRetry(uint status) => status is UaStatusCodes.BadNodeIdUnknown or UaStatusCodes.BadResourceUnavailable
        or UaStatusCodes.BadTooManyMonitoredItems or UaStatusCodes.BadOutOfService;

    /// <summary>保留服务状态供连接所有者决定是否恢复会话。</summary>
    private static void RequireGood(uint status)
    {
        if ((status & UaStatusCodeMasks.Severity) != 0) throw new UaException(status, "The subscription service rejected the operation.");
    }

    /// <summary>编号和位置不完整的成功响应不能用于安装订阅。</summary>
    private static UaException InvalidResult() => new(UaStatusCodes.BadDecodingError, "The subscription response has invalid identifiers or results.");
}
