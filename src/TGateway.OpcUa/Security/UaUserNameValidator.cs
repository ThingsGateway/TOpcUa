using System;

namespace TGateway.OpcUa;

/// <summary>
/// 同步验证已经过通道、应用签名及会话 nonce 认证的用户名和 UTF-8 密码。
/// 密码仅在回调期间有效，不得保留；实现须支持不同连接并发调用，返回 false 时拒绝激活。
/// </summary>
public delegate bool UaUserNameValidator(string userName, ReadOnlySpan<byte> passwordUtf8);
