using System;
using System.Collections.Generic;

using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>按源生成标准字段报告真实条件Call审计，使用已认证主体和实际逐方法结果，不以请求自报身份代替认证。</summary>
internal static class UaConditionAudit
{
    /// <summary>成功与失败使用同一快照边界，所有参数由UaEvent独占复制，审计不能改变原Call返回状态。</summary>
    internal static void Report(UaServer server, UaNode condition, UaConditionMethod method, CallMethodRequest request,
        CallMethodResult result, UaAuthenticatedUser? user, string? auditEntryId)
    {
        var type = method.Owner == UaNodeIds.AlarmMetricsType ? UaNodeIds.AuditUpdateMethodEventType : EventType(method.Id);
        var now = server.TimeProvider.GetUtcNow().UtcDateTime;
        var fields = new List<UaEventField>();
        foreach (var field in UaConditionDeclarations.Fields)
            if (server.AddressSpace.IsSubtypeOf(type, field.Owner))
                fields.Add(new UaEventField(field.BrowsePath, Value(field.Path, server, request, result, user, auditEntryId, now)));
        server.ReportEvent(new UaEvent(condition, type, condition.NodeId, "Method/" + method.Name, now,
            new UaLocalizedText("Condition method " + method.Name + "."), UaEvent.MinimumSeverity, fields.ToArray(), false));
    }

    /// <summary>标准专用事件按方法身份选择，其余条件操作保留通用AuditConditionEventType合同。</summary>
    private static UaNodeId EventType(UaNodeId method)
    {
        if (method == UaNodeIds.AlarmConditionTypeSilence) return UaNodeIds.AuditConditionSilenceEventType;
        if (method == UaNodeIds.AlarmConditionTypeSuppress || method == UaNodeIds.AlarmConditionTypeSuppress2
            || method == UaNodeIds.AlarmConditionTypeUnsuppress || method == UaNodeIds.AlarmConditionTypeUnsuppress2) return UaNodeIds.AuditConditionSuppressionEventType;
        if (method == UaNodeIds.AlarmConditionTypeReset || method == UaNodeIds.AlarmConditionTypeReset2) return UaNodeIds.AuditConditionResetEventType;
        if (method == UaNodeIds.AlarmConditionTypeRemoveFromService || method == UaNodeIds.AlarmConditionTypeRemoveFromService2
            || method == UaNodeIds.AlarmConditionTypePlaceInService || method == UaNodeIds.AlarmConditionTypePlaceInService2) return UaNodeIds.AuditConditionOutOfServiceEventType;
        if (method == UaNodeIds.ConditionTypeEnable || method == UaNodeIds.ConditionTypeDisable) return UaNodeIds.AuditConditionEnableEventType;
        if (method == UaNodeIds.ConditionTypeAddComment) return UaNodeIds.AuditConditionCommentEventType;
        if (method == UaNodeIds.AcknowledgeableConditionTypeAcknowledge) return UaNodeIds.AuditConditionAcknowledgeEventType;
        if (method == UaNodeIds.AcknowledgeableConditionTypeConfirm) return UaNodeIds.AuditConditionConfirmEventType;
        if (method == UaNodeIds.DialogConditionTypeRespond || method == UaNodeIds.DialogConditionTypeRespond2) return UaNodeIds.AuditConditionRespondEventType;
        if (method == UaNodeIds.ShelvedStateMachineTypeTimedShelve || method == UaNodeIds.ShelvedStateMachineTypeTimedShelve2
            || method == UaNodeIds.ShelvedStateMachineTypeOneShotShelve || method == UaNodeIds.ShelvedStateMachineTypeOneShotShelve2
            || method == UaNodeIds.ShelvedStateMachineTypeUnshelve || method == UaNodeIds.ShelvedStateMachineTypeUnshelve2) return UaNodeIds.AuditConditionShelvingEventType;
        return UaNodeIds.AuditConditionEventType;
    }

    /// <summary>准确保留方法参数与错误码；无效输入不被强制转型，也不因缺参数而阻止审计失败操作。</summary>
    private static UaVariant Value(string path, UaServer server, CallMethodRequest request, CallMethodResult result,
        UaAuthenticatedUser? user, string? auditEntryId, DateTime now)
    {
        var inputs = request.InputArguments ?? Array.Empty<UaVariant>();
        return path switch
        {
            "ActionTimeStamp" => UaVariant.FromDateTime(now),
            "Status" => UaVariant.FromBoolean((result.StatusCode & UaStatusCodeMasks.Severity) == 0),
            "StatusCodeId" => UaVariant.FromStatusCode(result.StatusCode),
            "ServerId" => new(UaBuiltInType.String, server.ApplicationUri),
            "ClientAuditEntryId" => new(UaBuiltInType.String, auditEntryId),
            "ClientUserId" => new(UaBuiltInType.String, user?.Subject),
            "ClientApplicationUri" => new(UaBuiltInType.String, user?.ApplicationUri),
            "MethodId" => new(UaBuiltInType.NodeId, request.MethodId),
            "InputArguments" => new(UaBuiltInType.Variant, inputs, true),
            "OutputArguments" => new(UaBuiltInType.Variant, result.OutputArguments ?? Array.Empty<UaVariant>(), true),
            "ConditionEventId" => inputs.Length > 0 && inputs[0].Type == UaBuiltInType.ByteString && !inputs[0].IsArray
                && inputs[0].Dimensions == null && inputs[0].Value is byte[] ? inputs[0] : new(UaBuiltInType.ByteString, Array.Empty<byte>()),
            "Comment" => inputs.Length > 1 && inputs[1].Type == UaBuiltInType.LocalizedText && !inputs[1].IsArray
                && inputs[1].Dimensions == null && inputs[1].Value is UaLocalizedText ? inputs[1] : new(UaBuiltInType.LocalizedText, default(UaLocalizedText)),
            "SelectedResponse" => UaVariant.FromUInt32(inputs.Length > 0 && inputs[0].Type == UaBuiltInType.Int32 && !inputs[0].IsArray
                && inputs[0].Dimensions == null && inputs[0].GetInt32() is >= 0 and var response ? (uint)response : uint.MaxValue),
            "ShelvingTime" => inputs.Length > 0 && inputs[0].Type == UaBuiltInType.Double && !inputs[0].IsArray
                && inputs[0].Dimensions == null ? inputs[0] : UaVariant.FromDouble(0),
            _ => default
        };
    }
}
