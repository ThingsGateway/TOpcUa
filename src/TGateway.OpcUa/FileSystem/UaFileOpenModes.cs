using System;

namespace TGateway.OpcUa;

/// <summary>
/// 文件打开的协议层与直接provider入口共用同一模式校验，保留只读末尾定位的标准语义。
/// </summary>
internal static class UaFileOpenModes
{
    /// <summary>
    /// 高位必须为零，至少声明一种访问能力，清空必须同时具备写能力。
    /// </summary>
    internal static void Validate(UaFileOpenMode mode)
    {
        const UaFileOpenMode access = UaFileOpenMode.Read | UaFileOpenMode.Write;
        const UaFileOpenMode supported = access | UaFileOpenMode.EraseExisting | UaFileOpenMode.Append;
        if ((mode & ~supported) != 0 || (mode & access) == 0
            || (mode & UaFileOpenMode.EraseExisting) != 0 && (mode & UaFileOpenMode.Write) == 0)
            throw new UaException(UaStatusCodes.BadInvalidArgument, "The file open mode is invalid.");
    }
}
