using System.Net;

namespace CodexAccountManager;

// Relays a callback to the listener owned by this exact app-server login. The CLI
// retains PKCE/token exchange and remains the sole authority for login completion.
internal sealed class OfficialOAuthCallbackSession : IDisposable
{
    private readonly Uri _redirect;
    private readonly string _state;
    private readonly CancellationTokenSource _lifetime;
    private readonly HttpClient _client;
    private int _busy;
    private bool _submitted;
    private volatile bool _closed;

    private OfficialOAuthCallbackSession(Uri redirect, string state, CancellationToken cancellation,
        HttpMessageHandler? handler = null)
    {
        _redirect = redirect;
        _state = state;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        _client = new HttpClient(handler ?? new HttpClientHandler
        {
            UseProxy = false, AllowAutoRedirect = false, UseCookies = false
        }) { Timeout = TimeSpan.FromSeconds(60) };
    }

    internal static OfficialOAuthCallbackSession? TryCreate(string loginUrl, CancellationToken cancellation,
        HttpMessageHandler? handler = null)
    {
        try
        {
            for (var depth = 0; depth < 3; depth++)
            {
                if (!CodexCliService.IsAllowedOfficialOAuthAuthorizationUri(loginUrl)) return null;
                var uri = new Uri(loginUrl);
                var query = ReadQuery(uri);
                if (uri.Host.Equals("chatgpt.com", StringComparison.OrdinalIgnoreCase))
                {
                    if (!query.TryGetValue("authorize_url", out loginUrl!)) return null;
                    continue;
                }
                if (!query.TryGetValue("redirect_uri", out var redirectText) ||
                    !query.TryGetValue("state", out var state) || string.IsNullOrWhiteSpace(state) ||
                    !Uri.TryCreate(redirectText, UriKind.Absolute, out var redirect) ||
                    !IsLoopback(redirect) || redirect.AbsolutePath != "/auth/callback" ||
                    redirect.Query.Length != 0 || redirect.Fragment.Length != 0) return null;
                return new OfficialOAuthCallbackSession(redirect, state, cancellation, handler);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or UriFormatException or InvalidOperationException) { }
        return null;
    }

    internal Uri ValidateCallback(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 16384 ||
            !Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) || !IsLoopback(uri) ||
            uri.Port != _redirect.Port || !SameLoopbackHost(uri, _redirect) ||
            uri.AbsolutePath != "/auth/callback" || uri.Fragment.Length != 0)
            throw new InvalidOperationException("请粘贴本次登录最终跳转的完整本机回调地址（包含 code 和 state）。");
        var query = ReadQuery(uri);
        if (!query.TryGetValue("state", out var state) || !string.Equals(state, _state, StringComparison.Ordinal))
            throw new InvalidOperationException("该链接不属于本次登录。请使用当前生成的登录链接重新授权。");
        if (query.ContainsKey("error"))
            throw new InvalidOperationException("浏览器返回了授权失败，请重新完成授权后复制回调地址。");
        if (!query.TryGetValue("code", out var code) || string.IsNullOrWhiteSpace(code) || code.Any(char.IsControl))
            throw new InvalidOperationException("链接中缺少有效授权码，请复制最终跳转的完整地址。");
        // Always use the trusted listener destination, never an arbitrary pasted URL.
        return new UriBuilder(_redirect)
        {
            Host = _redirect.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ? "127.0.0.1" : _redirect.Host,
            Query = "code=" + Uri.EscapeDataString(code) + "&state=" + Uri.EscapeDataString(_state)
        }.Uri;
    }

    internal async Task SubmitAsync(string callback)
    {
        if (_closed || _lifetime.IsCancellationRequested)
            throw new InvalidOperationException("本次登录已结束，请重新生成登录链接。");
        var target = ValidateCallback(callback);
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
            throw new InvalidOperationException("正在处理回调，请稍候。");
        try
        {
            if (_submitted) throw new InvalidOperationException("回调已提交，请等待官方登录结果。");
            using var request = new HttpRequestMessage(HttpMethod.Get, target);
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, _lifetime.Token);
            if ((int)response.StatusCode is < 200 or >= 400)
                throw new InvalidOperationException("官方登录组件未接受回调。请检查链接，或重新生成链接后授权。");
            // Some CLI versions finish only after visiting their local /success page.
            // Follow just this known endpoint; hosted success pages need no local visit.
            var location = response.Headers.Location;
            if ((int)response.StatusCode is >= 300 and < 400 && location != null)
            {
                var next = new Uri(target, location);
                if (IsLoopback(next) && SameLoopbackHost(next, _redirect) && next.Port == _redirect.Port &&
                    next.AbsolutePath == "/success" && next.Fragment.Length == 0)
                {
                    var localSuccess = new UriBuilder(next) { Host = target.Host }.Uri;
                    using var finish = await _client.GetAsync(localSuccess, HttpCompletionOption.ResponseHeadersRead, _lifetime.Token);
                    if (!finish.IsSuccessStatusCode)
                        throw new InvalidOperationException("回调已发送，完成确认失败。请等待官方结果或重新登录。");
                }
            }
            _submitted = true;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or ObjectDisposedException or UriFormatException)
        {
            // Do not include request URIs, authorization codes, state or response bodies.
            throw new InvalidOperationException("未收到本机登录组件的确认；若尚未显示已登录，请检查会话是否过期后重试。");
        }
        finally { Interlocked.Exchange(ref _busy, 0); }
    }

    private static bool IsLoopback(Uri uri) => uri.Scheme == "http" && uri.UserInfo.Length == 0 &&
        uri.Port > 0 && (uri.Host.ToLowerInvariant() is "localhost" or "127.0.0.1" or "[::1]" or "::1");

    private static bool SameLoopbackHost(Uri first, Uri second) =>
        first.Host.Equals(second.Host, StringComparison.OrdinalIgnoreCase) ||
        (first.Host.ToLowerInvariant() is "localhost" or "127.0.0.1") &&
        (second.Host.ToLowerInvariant() is "localhost" or "127.0.0.1");

    private static Dictionary<string, string> ReadQuery(Uri uri)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = item.Split('=', 2);
            var key = Uri.UnescapeDataString(parts[0].Replace('+', ' '));
            var value = parts.Length == 2 ? Uri.UnescapeDataString(parts[1].Replace('+', ' ')) : "";
            if (!result.TryAdd(key, value))
                throw new InvalidOperationException("链接包含重复参数，请重新复制完整回调地址。");
        }
        return result;
    }

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        _lifetime.Cancel();
        _client.Dispose();
        _lifetime.Dispose();
    }
}
