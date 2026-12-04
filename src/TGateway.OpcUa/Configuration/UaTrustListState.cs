using System;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>经验证且由管理器独占的完整目录与匹配验证器，暂存和发布共用同一不可变代次。</summary>
internal sealed record UaTrustListState(TrustListDataType Data, UaCertificateValidator Validator, byte[] Encoded, DateTime UpdatedAt = default);
