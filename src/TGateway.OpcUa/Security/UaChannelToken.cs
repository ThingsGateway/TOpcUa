using System;
using System.Security.Cryptography;

namespace TGateway.OpcUa;

/// <summary>
/// 独立一代对称密钥与单调有效期，旧代只在接收交叠窗口内继续认证在途消息。
/// </summary>
internal sealed class UaChannelToken : IDisposable
{
    /// <summary>
    /// 客户端接收响应允许四分之一有效期的传输宽限，服务器接收请求没有该宽限。
    /// </summary>
    private const double ResponseGraceFactor = 1.25;

    /// <summary>
    /// 期限只读所属宿主的单调时钟，远端 UTC 时间不控制本地有效期。
    /// </summary>
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// 请求发出或服务器创建 Token 时固定的单调起点。
    /// </summary>
    private readonly long _created;

    /// <summary>
    /// 毫秒期限在安装时换算为所属时钟刻度，每块只读取一次单调时间而不重复创建 TimeSpan。
    /// </summary>
    private readonly double _lifetimeTicks;

    /// <summary>
    /// 服务器见到新代消息后立即拒绝旧代请求，材料仍由通道在双方向排空后清除。
    /// </summary>
    private bool _receiveRetired;

    /// <summary>
    /// 当前代的非零线上身份，不从密钥内容推测。
    /// </summary>
    internal uint Id { get; }

    /// <summary>
    /// 决定发送激活规则和响应接收宽限的连接角色。
    /// </summary>
    internal bool IsClient { get; }

    /// <summary>
    /// 当前代独占发送材料和密码实例，None 模式为空引用。
    /// </summary>
    internal UaSymmetricKeys? SendKeys { get; }

    /// <summary>
    /// 当前代独占接收材料和密码实例，与发送方向分别退场。
    /// </summary>
    internal UaSymmetricKeys? ReceiveKeys { get; }

    /// <summary>
    /// 发送不使用接收宽限，精确截止时刻已过期。
    /// </summary>
    internal bool CanSend => ElapsedTicks < _lifetimeTicks;

    /// <summary>
    /// 客户端按响应宽限保留在途结果，服务器严格执行请求有效期。
    /// </summary>
    internal bool CanReceive => !_receiveRetired && ElapsedTicks < _lifetimeTicks * (IsClient ? ResponseGraceFactor : 1);

    /// <summary>
    /// 普通业务按需在四分之三有效期后触发一次串行续期，不启动后台轮询。
    /// </summary>
    internal bool RenewalRequired => ElapsedTicks >= _lifetimeTicks * 0.75;

    /// <summary>
    /// 经过的原生刻度与预先换算的期限比较，不读取 UTC 时间或重复查询时钟频率。
    /// </summary>
    private long ElapsedTicks => unchecked(_timeProvider.GetTimestamp() - _created);

    /// <summary>
    /// 先完整派生一代材料再交给通道发布，失败时清除本次申请的全部秘密。
    /// </summary>
    internal UaChannelToken(uint id, uint lifetime, ReadOnlySpan<byte> clientNonce, ReadOnlySpan<byte> serverNonce,
        bool isClient, TimeProvider timeProvider, long created, UaMessageProtection? protection = null)
    {
        if (id == 0 || lifetime == 0)
        {
            throw new UaException(UaStatusCodes.BadSecureChannelTokenUnknown, "The secure channel token has an invalid identifier or lifetime.");
        }
        Id = id;
        IsClient = isClient;
        _lifetimeTicks = lifetime * (timeProvider.TimestampFrequency / 1000.0);
        _created = created;
        _timeProvider = timeProvider;
        if (protection != null)
        {
            var send = new byte[protection.KeyMaterialLength];
            var receive = new byte[protection.KeyMaterialLength];
            try
            {
                protection.DeriveKeys(clientNonce, serverNonce, isClient ? send : receive, isClient ? receive : send, isClient);
                SendKeys = new UaSymmetricKeys(send, protection.SecurityPolicy, protection.Mode, false);
                ReceiveKeys = new UaSymmetricKeys(receive, protection.SecurityPolicy, protection.Mode, true);
            }
            catch
            {
                Dispose();
                CryptographicOperations.ZeroMemory(send);
                CryptographicOperations.ZeroMemory(receive);
                throw;
            }
        }
    }

    /// <summary>
    /// 新代已认证后撤销旧代接收资格，不与正在发送旧代响应的线程交叉清除密钥。
    /// </summary>
    internal void RetireReceive()
    {
        _receiveRetired = true;
    }

    /// <summary>
    /// 退出窗口或通道关闭时清除当前代的双方向秘密，可重复调用。
    /// </summary>
    public void Dispose()
    {
        SendKeys?.Dispose();
        ReceiveKeys?.Dispose();
    }
}
