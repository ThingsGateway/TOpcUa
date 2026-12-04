namespace TGateway.OpcUa;

/// <summary>编译期确定的标准HTTP路径和具体服务类型身份，不保存反射Type或运行时创建委托。</summary>
/// <param name="Path">以斜杠开始的标准小写相对服务路径。</param>
/// <param name="OperationId">标准OpenAPI中的服务操作名称。</param>
/// <param name="RequestDataType">请求无信封正文的标准数据类型。</param>
/// <param name="RequestEncoding">源生成请求模型的Binary身份，用于统一服务目录查找。</param>
/// <param name="ResponseDataType">响应无信封正文的标准数据类型。</param>
public readonly record struct UaWebApiRoute(string Path, string OperationId, uint RequestDataType, uint RequestEncoding, uint ResponseDataType);
