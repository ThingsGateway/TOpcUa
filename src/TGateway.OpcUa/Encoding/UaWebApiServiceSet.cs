using System.Text.Json.Serialization;

namespace TGateway.OpcUa;

/// <summary>显式选择Part6 G.3的完整路由或标准八项无会话路由，文档与实际HTTP分派使用同一选择。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<UaWebApiServiceSet>))]
public enum UaWebApiServiceSet
{
    /// <summary>公开28个标准服务，Session服务与启用后的无会话调用共用原业务运行时。</summary>
    AllServices,

    /// <summary>仅公开Read、Write、HistoryRead、HistoryUpdate、Call、Browse、BrowseNext及Translate。</summary>
    Sessionless
}
