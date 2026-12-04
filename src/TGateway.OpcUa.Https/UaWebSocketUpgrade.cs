using System;
using System.Threading.Tasks;

using TouchSocket.Http;

using HttpStatusCode = System.Net.HttpStatusCode;

namespace TGateway.OpcUa.Https;

/// <summary>UACP 与 JSON 入口共享严格的原生升级前置条件，实际握手仍由 TouchSocket 完成。</summary>
internal static class UaWebSocketUpgrade
{
    /// <summary>仅接受固定映射及可选 OpenAPI bearer 变体，不在一次升级中切换服务合同。</summary>
    internal static string? SelectProtocol(HttpRequest request, string expected, bool allowBearer = false)
    {
        if (request.Method != TouchSocket.Http.HttpMethod.Get || !request.IsUpgrade() || request.ContentLength != 0 || request.IsChunk
            || request.Headers.Get("Sec-WebSocket-Version").ToString() != "13"
            || request.Headers.Get("Sec-WebSocket-Extensions").Count != 0) return null;
        var keys = request.Headers.Get("Sec-WebSocket-Key");
        Span<byte> key = stackalloc byte[16];
        if (keys.Count != 1 || !Convert.TryFromBase64String(keys[0], key, out var written) || written != key.Length) return null;
        var upgrade = request.Headers.Get(HttpHeaders.Upgrade);
        if (upgrade.Count != 1 || !upgrade[0].Equals("websocket", StringComparison.OrdinalIgnoreCase)) return null;
        string? bearer = null;
        foreach (var line in request.Headers.Get("Sec-WebSocket-Protocol"))
            foreach (var value in line.Split(','))
            {
                var protocol = value.Trim();
                if (protocol == expected) return expected;
                if (allowBearer && protocol.StartsWith(UaWebSocketProfiles.OpenApiBearerPrefix, StringComparison.Ordinal)
                    && ValidToken(protocol.AsSpan(UaWebSocketProfiles.OpenApiBearerPrefix.Length))) bearer ??= protocol;
            }
        return bearer;
    }

    /// <summary>子协议内的凭据必须是合法 HTTP token，拒绝空值、空白、分隔符及控制字符。</summary>
    internal static bool ValidToken(ReadOnlySpan<char> token)
    {
        if (token.IsEmpty || token.Length > UaSessionlessOptions.MaximumAccessTokenLength) return false;
        foreach (var value in token)
            if (!char.IsAsciiLetterOrDigit(value) && value is not ('!' or '#' or '$' or '%' or '&' or '\'' or '*' or '+' or '-' or '.' or '^' or '_' or '`' or '|' or '~'))
                return false;
        return true;
    }

    /// <summary>拒绝升级后先排空准确HTTP响应，连接所有者的后续关闭不能抢先丢弃TLS发送管线。</summary>
    internal static async Task RejectAsync(IHttpSessionClient client, HttpContextEventArgs e, HttpStatusCode status)
    {
        e.Handled = true;
        e.Context.Request.KeepAlive = false;
        e.Context.Response.Headers[HttpHeaders.Connection] = "close";
        e.Context.Response.SetStatus((int)status, status.ToString());
        e.Context.Response.ContentLength = 0;
        await e.Context.Response.AnswerAsync(client.ClosedToken).ConfigureAwait(false);
        if (client is UaHttpsSessionClient session)
            await session.WebSocketTransport.CompleteSendAsync(client.ClosedToken).ConfigureAwait(false);
    }
}
